using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.ViewModels.Profile;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns profile settings and images independently of optional text bootstrap and active media.</summary>
public sealed partial class MainWindowViewModel
{
    private bool _disableProfileAnimations;
    internal bool ProfileAnimationsAllowed => !DisableProfileAnimations;
    internal event Action<bool>? ProfileAnimationsAllowedChanged;
    internal Task ProfileAnimationSave { get; private set; } = Task.CompletedTask;
    [ObservableProperty] public partial TextValue? ProfileAnimationError { get; private set; }

    public bool DisableProfileAnimations
    {
        get => _disableProfileAnimations;
        set
        {
            if (_lifetime.IsCancellationRequested || !SetProperty(ref _disableProfileAnimations, value)) return;
            ProfileAnimationError = null;
            ProfileAnimationsAllowedChanged?.Invoke(ProfileAnimationsAllowed);
            if (ProfileAnimationSave.IsCompleted) ProfileAnimationSave = SaveProfileAnimationsAsync();
        }
    }

    private async Task SaveProfileAnimationsAsync()
    {
        try
        {
            // Recheck after each write so rapid toggles persist the latest selection.
            while (_localProfile.DisableProfileAnimations != DisableProfileAnimations)
                await _localProfile.SaveProfileAnimationsAsync(DisableProfileAnimations, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SaveProfileAnimations");
            if (!SetProperty(ref _disableProfileAnimations, _localProfile.DisableProfileAnimations,
                    nameof(DisableProfileAnimations))) return;
            ProfileAnimationsAllowedChanged?.Invoke(ProfileAnimationsAllowed);
            ProfileAnimationError = TextValue.Resource("ProfileAnimationSaveFailed");
        }
    }

    private readonly Dictionary<ServerContextKey, ProfileSession> _profiles = [];
    private readonly ProfileDeliveryQueue _profileDelivery;
    private readonly DesktopLocalProfile _localProfile;
    [ObservableProperty] public partial ProfileEditorViewModel? ProfileEditor { get; private set; }
    private Func<bool, CancellationToken, Task<ProfileAvatarContent?>>? _profileImagePicker;
    private Func<Uri, Task>? _profileLinkLauncher;
    private long _localAvatarVersion;
    private Avalonia.Media.Imaging.Bitmap? _localAvatarImage;
    public ProfileSession? CurrentProfile =>
        ActiveContext is { IsConnected: true } entry && _profiles.TryGetValue(entry.Key, out var value) ? value : null;

    /// <summary>Returns the local avatar independently of the selected server and connection state.</summary>
    public AvatarImageItem SelfAvatar { get; } = new();

    public string SelfDisplayName => _localProfile.DisplayName;
    public string SelfAccentColor => _localProfile.Snapshot.AccentColor;
    public TextValue UserStatusText => PresencePresentation.Text(SelfPresence);

    public string SelfInitials
    {
        get
        {
            var initials = string.Concat(SelfDisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2).Select(part => StringInfo.GetNextTextElement(part))).ToUpperInvariant();
            return string.IsNullOrWhiteSpace(initials) ? "R" : initials;
        }
    }

    public void SetProfileImagePicker(Func<bool, CancellationToken, Task<ProfileAvatarContent?>>? picker)
    {
        _profileImagePicker = picker;
        ProfileEditor?.SetImagePicker(picker);
    }

    internal void SetProfileLinkLauncher(Func<Uri, Task>? launcher)
    {
        _profileLinkLauncher = launcher;
        ProfileCard.SetLinkLauncher(launcher);
        ProfileEditor?.Preview.SetLinkLauncher(launcher);
    }

    public bool CanEditProfileSettings => ProfileEditor?.IsBusy != true && ProfilePasswordSettings?.IsBusy != true;
    public bool HasProfileDraft => ProfileEditor?.HasChanges == true;
    public bool CanSaveProfileSettings => CanEditProfileSettings && HasProfileDraft;

    private void EnsureProfileEditor()
    {
        if (ProfileEditor is not null) return;
        var editor = new ProfileEditorViewModel(SaveProfileDecorationAsync) { PresenceSelector = PresenceSelector };
        editor.Load(_localProfile.Snapshot);
        editor.SetImagePicker(_profileImagePicker);
        editor.Preview.SetLinkLauncher(_profileLinkLauncher);
        editor.PropertyChanged += OnProfileEditorChanged;
        ProfileEditor = editor;
        OnPropertyChanged(nameof(CanEditProfileSettings));
        OnPropertyChanged(nameof(CanSaveProfileSettings));
    }

    private void OnProfileEditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ProfileEditorViewModel.IsBusy))
            OnPropertyChanged(nameof(CanEditProfileSettings));
        if (args.PropertyName is nameof(ProfileEditorViewModel.IsBusy) or nameof(ProfileEditorViewModel.HasChanges))
        {
            OnPropertyChanged(nameof(HasProfileDraft));
            OnPropertyChanged(nameof(CanSaveProfileSettings));
        }
    }

    private void OnProfilePasswordSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ProfilePasswordSettingsViewModel.IsBusy))
        {
            OnPropertyChanged(nameof(CanEditProfileSettings));
            OnPropertyChanged(nameof(CanSaveProfileSettings));
        }
    }

    [RelayCommand]
    private void DiscardProfileSettings()
    {
        if (!CanEditProfileSettings) return;
        ProfileEditor?.Load(_localProfile.Snapshot);
    }

    [RelayCommand]
    private async Task SaveProfileSettingsAsync()
    {
        if (!CanSaveProfileSettings) return;
        if (ProfileEditor is { HasChanges: true } editor)
            await editor.SaveDraftAsync(token: _lifetime.Token);
    }

    private ProfileSession? EnsureProfileSession(ServerContext context)
    {
        if (context.SessionToken is null) return null;
        var api = _apis.Profiles;
        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
        if (_profiles.TryGetValue(key, out var previous) && previous.Matches(context))
        {
            previous.UpdateCredentials(context);
            if (!UseNetworkProfile(context)) _profileDelivery.Enqueue(key);
            _profileDelivery.Flush(key, previous);
            return previous;
        }

        RetireProfileSession(key);
        var session = new ProfileSession(context, api, _lifetime.Token);
        session.PropertyChanged += OnProfilePropertyChanged;
        _profiles[key] = session;
        foreach (var chat in _chats.Values.Where(chat =>
                     chat.ContextKey.InstanceId == context.InstanceId && chat.UserId == context.UserId))
            chat.SetProfileSession(session);
        RefreshProfilePresentation();
        if (ActiveContext?.Key == key) Voice?.SetProfileSession(session);
        // A new connection must restore decoration removed by the server's inactivity policy.
        _profileDelivery.Invalidate(key);
        if (!UseNetworkProfile(context) || context.IsFirstConnection) _profileDelivery.Enqueue(key);
        return session;
    }

    private void RetireProfileSession(ServerContextKey key)
    {
        if (CardSession.Context?.Key == key) CloseProfileCard();
        if (!_profiles.Remove(key, out var previous)) return;
        previous.PropertyChanged -= OnProfilePropertyChanged;
        previous.Dispose();
        RefreshProfilePresentation();
        if (ReferenceEquals(CurrentProfile, previous)) Voice?.SetProfileSession(null);
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        RefreshProfilePresentation();
    }

    private void RefreshProfilePresentation()
    {
        SelfAvatar.ApplyProfileAccent(SelfAccentColor, 0);
        foreach (var property in new[]
                 {
                     nameof(CurrentProfile), nameof(SelfAvatar), nameof(SelfDisplayName), nameof(SelfAccentColor),
                     nameof(SelfInitials), nameof(UserStatusText), nameof(SelfPresence)
                 }) OnPropertyChanged(property);
    }

    private void InitializeLocalProfile()
    {
        _connections?.PresenceProvider = () => _localProfile.SelectedPresence;
        Nickname = _localProfile.DisplayName;
        RefreshProfilePresentation();
        _ = ReloadLocalAvatarAsync();
    }

    private async Task ReloadLocalAvatarAsync()
    {
        var version = ++_localAvatarVersion;
        var avatar = _localProfile.Avatar;
        SelfAvatar.SetLoading(avatar is not null);
        Avalonia.Media.Imaging.Bitmap? bitmap = null;
        try
        {
            if (avatar is not null)
                bitmap = await AvatarImageProcessor.DecodeAsync(avatar.Bytes, _lifetime.Token).ConfigureAwait(true);
            if (_lifetime.IsCancellationRequested || version != _localAvatarVersion) return;
            SelfAvatar.SetImage(bitmap);
            SelfAvatar.SetContent(avatar);
            SelfAvatar.SetCrop(_localProfile.Snapshot.AvatarCrop);
            var previous = _localAvatarImage;
            _localAvatarImage = bitmap;
            previous?.Dispose();
            bitmap = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "LocalAvatarLoad", LogEventLevel.Debug);
        }
        finally
        {
            if (version == _localAvatarVersion) SelfAvatar.SetLoading(false);
            bitmap?.Dispose();
        }
    }

    private bool UseNetworkProfile(ServerContext context) => _networkSync is not null &&
        context.ServerInfo?.Network is { Enabled: true, Profiles: true } && DesktopNetwork.SyncEnabled;

    private void QueueLocalProfileForAllServers()
    {
        QueueNetworkChange();
        foreach (var entry in Contexts) _profileDelivery.Enqueue(entry.Key);
    }

    private void OnChatProfileChanged(Chat.TextChatViewModel chat, ProfileChanged notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested) return;
            var context = CurrentChatContext(chat);
            if (context is null ||
                !_profiles.TryGetValue(new ServerContextKey(context.InstanceId, context.ServerAddress),
                    out var session)) return;
            session.ProfileChanged(notice);
            if (CardSession.MatchesChat(chat)) CardSession.Refresh(notice.UserId);
            if (notice.UserId != context.UserId) return;

            QueueNetworkChange();
            _ = RefreshProfileAfterNoticeAsync(session);
        });
    }

    private async Task<ProfileEditorSnapshot> SaveProfileDecorationAsync(ProfileEditorSnapshot original,
        ProfileEditorSnapshot snapshot, CancellationToken token)
    {
        await _localProfile.SaveDecorationAsync(original, snapshot, token).ConfigureAwait(true);
        Nickname = _localProfile.DisplayName;
        UpdateManualGameMappings();
        await PublishCurrentGameAsync().ConfigureAwait(true);
        await ReloadLocalAvatarAsync().ConfigureAwait(true);
        RefreshProfilePresentation();
        QueueLocalProfileForAllServers();
        return _localProfile.Snapshot;
    }

    private async Task RefreshProfileAfterNoticeAsync(ProfileSession session)
    {
        try
        {
            await session.RefreshAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ProfileSnapshot", LogEventLevel.Debug);
        }
    }
}
