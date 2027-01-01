using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Converters;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Presents a borrowed avatar bitmap whose storage and retirement belong to ClientCache.</summary>
public sealed partial class AvatarImageItem : ObservableObject
{
    private static readonly Color DefaultAccent = ProfileAccentBrushConverter.ResolveAccent(null);
    private static readonly IBrush DefaultBackground = new ImmutableSolidColorBrush(DefaultAccent);
    private static readonly IBrush DefaultForeground = new ImmutableSolidColorBrush(ColorContrast.ForegroundOn(DefaultAccent));
    private Bitmap? _image;
    private Color _fallbackColor = DefaultAccent;
    private long _observedProfileVersion = -1;
    private long _accentVersion = -1;

    public AvatarImageItem() { }

    internal AvatarImageItem(string? accentColor, long profileVersion) =>
        ApplyProfileAccent(accentColor, profileVersion);

    public IBrush FallbackBackground { get; private set; } = DefaultBackground;
    public IBrush FallbackForeground { get; private set; } = DefaultForeground;
    public IBrush Background => HasImageOrLoading ? Brushes.Transparent : FallbackBackground;

    internal void ObserveProfileVersion(long version) =>
        _observedProfileVersion = Math.Max(_observedProfileVersion, version);

    /// <summary>Accepts complete profile metadata, without clearing the known accent on partial avatar events.</summary>
    internal void ApplyProfileAccent(string? accentColor, long profileVersion)
    {
        if (profileVersion < _observedProfileVersion ||
            (profileVersion == _accentVersion && accentColor is null)) return;
        ObserveProfileVersion(profileVersion);
        _accentVersion = profileVersion;
        var color = ProfileAccentBrushConverter.ResolveAccent(accentColor);
        if (color == _fallbackColor) return;
        _fallbackColor = color;
        FallbackBackground = color == DefaultAccent ? DefaultBackground : new ImmutableSolidColorBrush(color);
        FallbackForeground = color == DefaultAccent ? DefaultForeground :
            new ImmutableSolidColorBrush(ColorContrast.ForegroundOn(color));
        OnPropertyChanged(nameof(FallbackBackground));
        OnPropertyChanged(nameof(FallbackForeground));
        OnPropertyChanged(nameof(Background));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImageOrLoading), nameof(Background))]
    public partial bool IsLoading { get; private set; }

    public bool HasImageOrLoading => _image is not null || Content is not null || IsLoading;

    internal void SetLoading(bool value)
    {
        IsLoading = value;
    }

    public ProfileCropDto? Crop { get; private set; }

    internal void SetCrop(ProfileCropDto? value)
    {
        if (Crop == value) return;
        Crop = value;
        OnPropertyChanged(nameof(Crop));
    }

    internal void ApplyMetadata(ProfileCropDto? crop, bool invalidateImage)
    {
        var cropChanged = Crop != crop;
        var contentChanged = invalidateImage && Content is not null;
        Crop = crop;
        if (invalidateImage)
        {
            _image = null;
            Content = null;
        }

        if (cropChanged) OnPropertyChanged(nameof(Crop));
        // A visible placeholder also needs to request the first avatar when it becomes available.
        if (invalidateImage) Refresh();

        if (contentChanged) OnPropertyChanged(nameof(Content));
    }

    public ProfileAvatarContent? Content { get; private set; }

    internal void SetContent(ProfileAvatarContent? value)
    {
        var hadMedia = HasImageOrLoading;
        Content = value;
        OnPropertyChanged(nameof(Content));
        if (hadMedia != HasImageOrLoading) NotifyMediaVisibility();
    }

    internal Action? OnDemand { get; set; }
    internal Action? OnEvicted { get; set; }

    public Bitmap? Image
    {
        get
        {
            OnDemand?.Invoke();
            return _image;
        }
    }

    public bool HasImage
    {
        get
        {
            OnDemand?.Invoke();
            return _image is not null;
        }
    }

    internal bool IsCached => _image is not null;

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Image));
        OnPropertyChanged(nameof(HasImage));
        NotifyMediaVisibility();
    }

    private void NotifyMediaVisibility()
    {
        OnPropertyChanged(nameof(HasImageOrLoading));
        OnPropertyChanged(nameof(Background));
    }

    internal void SetImage(Bitmap? value)
    {
        if (ReferenceEquals(_image, value)) return;
        _image = value;
        Refresh();
    }

    internal void Evict(Bitmap image)
    {
        if (!ReferenceEquals(_image, image)) return;
        OnEvicted?.Invoke();
        SetImage(null);
        SetContent(null);
    }
}

internal readonly record struct AvatarReference(
    Guid UserId,
    long Version,
    bool HasAvatar,
    ProfileCropDto? Crop = null,
    long ProfileVersion = 0,
    bool IncludesCrop = false,
    string? AccentColor = null,
    bool IncludesAccentColor = false);

/// <summary>Owns profile access and avatar presentations while ClientCache owns decoded bitmap storage and load limits.</summary>
public sealed class ProfileSession : ObservableObject, IDisposable
{
    private readonly IDisposable _cacheRegistration;
    private readonly IProfileApi _api;
    private readonly ServerContext _context;
    private string _accessToken;
    private readonly Guid _userId;
    private readonly Guid _imageScope = Guid.NewGuid();
    private readonly CancellationTokenSource _lifetime;
    private readonly Dictionary<Guid, AvatarEntry> _entries = [];
    private readonly Dictionary<string, HashSet<Guid>> _scopes = [];
    private bool _disposed;
    private bool _clearingImages;
    private readonly Dictionary<Guid, Infrastructure.Appearance.RoleNicknameAppearance> _nicknameColors = [];

    public Infrastructure.Appearance.RoleNicknameAppearance GetNickname(Guid userId)
    {
        if (!_nicknameColors.TryGetValue(userId, out var value))
            _nicknameColors[userId] = value = new Infrastructure.Appearance.RoleNicknameAppearance();
        return value;
    }

    internal void ApplyRoleColors(IEnumerable<MemberCardDto> members)
    {
        var colors = members.GroupBy(member => member.UserId)
            .ToDictionary(group => group.Key,
                group => Infrastructure.Appearance.RoleNicknameAppearance.Resolve(group.First().Roles));
        foreach (var member in colors) GetNickname(member.Key).Color = member.Value;
        foreach (var existing in _nicknameColors.Where(item => !colors.ContainsKey(item.Key)))
            existing.Value.Color = null;
    }

    public ProfileSession(ServerContext context, IProfileApi api, CancellationToken lifetime)
    {
        _context = context;
        _api = api;
        _accessToken = context.SessionToken ??
                       throw new ArgumentException("A profile session requires authorization.", nameof(context));
        _userId = context.UserId;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Token = _lifetime.Token;
        _cacheRegistration = ClientCache.Shared.Register(() =>
        {
            ClearImageCache();
            return Task.CompletedTask;
        }, ResumeImageLoading);
    }

    public ProfileDto? Profile { get; private set; }
    public AvatarImageItem SelfAvatar => GetAvatar(_context.UserId);
    public CancellationToken Token { get; }

    public bool Matches(ServerContext context)
    {
        return !_disposed && context.UserId == _userId &&
               context.InstanceId == _context.InstanceId &&
               context.ServerAddress == _context.ServerAddress;
    }

    /// <summary>Rotates request credentials without retiring authorized profile presentations or their image cache.</summary>
    public void UpdateCredentials(ServerContext context)
    {
        if (!Matches(context)) throw new ArgumentException("The profile identity changed.", nameof(context));
        _accessToken = context.SessionToken ??
                       throw new ArgumentException("Authorization is required.", nameof(context));
        foreach (var entry in _entries.Values)
            if (entry is { Loaded: false, Loading: null })
            {
                entry.RetryAfter = DateTimeOffset.MinValue;
                entry.Presentation.Refresh();
            }
    }

    public AvatarImageItem GetAvatar(Guid userId)
    {
        if (_entries.TryGetValue(userId, out var entry)) return entry.Presentation;

        _entries.Add(userId, entry = new AvatarEntry());
        entry.Presentation.OnDemand = () => EnsureAvatarLoaded(userId, entry);
        entry.Presentation.OnEvicted = () =>
        {
            entry.Loaded = false;
            entry.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
        };

        return entry.Presentation;
    }

    internal void ReplaceScope(string scope, IEnumerable<AvatarReference> references)
    {
        if (_disposed) return;
        var values = references.ToArray();
        var replacedUsers = values.Select(value => value.UserId).ToHashSet();
        var removedUsers = _scopes.TryGetValue(scope, out var previousUsers)
            ? previousUsers.Where(userId => !replacedUsers.Contains(userId)).ToArray()
            : [];
        _scopes[scope] = replacedUsers;
        foreach (var value in values) Authorize(value);
        foreach (var userId in removedUsers)
            if (!_scopes.Values.Any(users => users.Contains(userId)) && _entries.TryGetValue(userId, out var entry))
            {
                var loading = entry.Loading;
                entry.Loading = null;
                loading?.Cancel();
                if (entry.Loading is null) entry.Presentation.SetLoading(false);
            }
    }

    /// <summary>Adds authorized references to an existing scope without rebuilding its membership.</summary>
    internal void AppendScope(string scope, IEnumerable<AvatarReference> references)
    {
        if (_disposed) return;
        if (!_scopes.TryGetValue(scope, out var users)) _scopes.Add(scope, users = []);
        foreach (var reference in references)
        {
            users.Add(reference.UserId);
            Authorize(reference);
        }
    }

    internal void ClearScope(string scope)
    {
        ReplaceScope(scope, []);
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;
        var value = await _api.GetProfileAsync(_context.ServerAddress, _accessToken, Token).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => ApplyProfile(value), DispatcherPriority.Default, Token);
    }

    public async Task UpdateAsync(ProfileUpdate update)
    {
        var value = await _api.UpdateProfileAsync(_context.ServerAddress, _accessToken, update, Token)
            .ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => ApplyProfile(value), DispatcherPriority.Default, Token);
    }

    public void ProfileChanged(ProfileChanged notice)
    {
        if (_disposed || !_entries.TryGetValue(notice.UserId, out var entry)) return;
        entry.Presentation.ObserveProfileVersion(notice.ProfileVersion);
        if (notice.AvatarVersion <= entry.Version) return;
        if (_scopes.Values.Any(users => users.Contains(notice.UserId)))
            Authorize(new AvatarReference(notice.UserId, notice.AvatarVersion, true,
                ProfileVersion: notice.ProfileVersion));
    }

    internal void ApplyProfile(ProfileDto value)
    {
        if (_disposed || value.UserId != _context.UserId || value.ProfileVersion < (Profile?.ProfileVersion ?? -1) ||
            value.AvatarVersion < (Profile?.AvatarVersion ?? -1) ||
            (_entries.TryGetValue(value.UserId, out var known) &&
             (value.AvatarVersion < known.Version || value.ProfileVersion < known.ProfileVersion))) return;
        Profile = value;
        ReplaceScope("self",
        [
            new AvatarReference(value.UserId, value.AvatarVersion, value.HasAvatar, value.AvatarCrop,
                value.ProfileVersion, IncludesCrop: value.HasAvatar, AccentColor: value.AccentColor, IncludesAccentColor: true)
        ]);
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(SelfAvatar));
    }

    private void Authorize(AvatarReference value)
    {
        GetAvatar(value.UserId);
        var entry = _entries[value.UserId];
        if (value.Version < entry.Version ||
            (value.Version == entry.Version && value.ProfileVersion < entry.ProfileVersion)) return;
        var invalidateImage = value.Version != entry.Version || value.HasAvatar != entry.HasAvatar;
        entry.ProfileVersion = Math.Max(entry.ProfileVersion, value.ProfileVersion);
        entry.Presentation.ObserveProfileVersion(value.ProfileVersion);
        if (invalidateImage)
        {
            entry.Version = value.Version;
            entry.HasAvatar = value.HasAvatar;
            entry.RetryAfter = DateTimeOffset.MinValue;
            entry.Loading?.Cancel();
            entry.Loading = null;
            entry.Presentation.SetLoading(false);
            entry.Loaded = false;
        }

        // Message and presence references omit the crop. A full snapshot can explicitly reset it.
        var crop = value.IncludesCrop ? value.Crop : value.Crop ?? entry.Presentation.Crop;
        entry.Presentation.ApplyMetadata(crop, invalidateImage);
        if (value.IncludesAccentColor)
            entry.Presentation.ApplyProfileAccent(value.AccentColor, value.ProfileVersion);
    }

    private void EnsureAvatarLoaded(Guid userId, AvatarEntry entry)
    {
        if (_disposed || _clearingImages || ClientCache.Shared.IsClearing || !entry.HasAvatar ||
            !_scopes.Values.Any(users => users.Contains(userId))) return;
        if (entry.Loaded)
        {
            ClientCache.Shared.TouchAvatar(_context, _imageScope, userId, entry.Version);
            return;
        }

        if (entry.Loading is not null || entry.RetryAfter > DateTimeOffset.UtcNow) return;
        entry.Loading = CancellationTokenSource.CreateLinkedTokenSource(Token);
        entry.Presentation.SetLoading(true);
        _ = LoadAsync(userId, entry.Version, entry, entry.Loading);
    }

    private async Task LoadAsync(Guid userId, long version, AvatarEntry entry, CancellationTokenSource owner)
    {
        try
        {
            bool IsCurrent()
            {
                return !_disposed && !owner.IsCancellationRequested && ReferenceEquals(entry.Loading, owner) &&
                       entry.Version == version && _scopes.Values.Any(users => users.Contains(userId));
            }

            var applied = await ClientCache.Shared.BindAvatarAsync(_context, _imageScope, _accessToken, userId, version,
                _api,
                entry.Presentation, IsCurrent, owner.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsCurrent()) entry.Loaded = applied && entry.Presentation.IsCached;
            }, DispatcherPriority.Default, owner.Token);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            /* A failed or unauthorized image stays a placeholder and can be retried by a fresh snapshot. */
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(entry.Loading, owner)) return;
                entry.Loading = null;
                entry.Presentation.SetLoading(false);
                if (!entry.Loaded) entry.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            });
            owner.Dispose();
        }
    }

    private static void ClearEntry(AvatarEntry entry)
    {
        entry.Loading?.Cancel();
        entry.Loading = null;
        entry.Presentation.SetLoading(false);
        entry.Loaded = false;
        entry.Presentation.SetImage(null);
        entry.Presentation.SetContent(null);
    }

    private void ClearImageCache()
    {
        _clearingImages = true;
        foreach (var entry in _entries.Values)
        {
            ClearEntry(entry);
            entry.RetryAfter = DateTimeOffset.MinValue;
        }
    }

    private void ResumeImageLoading()
    {
        if (_disposed) return;
        _clearingImages = false;
        foreach (var entry in _entries.Values.ToArray()) entry.Presentation.Refresh();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _cacheRegistration.Dispose();
        foreach (var entry in _entries.Values) ClearEntry(entry);
        _scopes.Clear();
        Profile = null;
        OnPropertyChanged(nameof(Profile));
        // Outstanding fetch owners retain their tokens until completion.
        _lifetime.Dispose();
    }

    /// <summary>Tracks a reusable presentation, its authorized version and the exact request allowed to publish it.</summary>
    private sealed class AvatarEntry
    {
        public AvatarImageItem Presentation { get; } = new();
        public long Version { get; set; } = -1;
        public long ProfileVersion { get; set; }
        public bool HasAvatar { get; set; }
        public bool Loaded { get; set; }
        public DateTimeOffset RetryAfter { get; set; }
        public CancellationTokenSource? Loading { get; set; }
    }
}
