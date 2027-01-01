using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Themes;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists personal theme, layout and readability preferences independently of server configuration and credentials.</summary>
internal sealed class DesktopShellPreferences
{
    private volatile bool _useCpuScreenProcessing;
    private readonly Lock _writeGate = new();
    private DispatcherTimer? _saveTimer;
    private Task _pendingWrite = Task.CompletedTask;
    private long _revision;

    public const int DefaultElementCornerRadius = 4;
    public const int MaximumElementCornerRadius = 16;

    private static string FilePath => DesktopDataDirectory.File("shell.json");

    public string ThemeId { get; set; } = DesktopThemeOption.Nox.Id;
    public int ElementCornerRadius { get; set; } = DefaultElementCornerRadius;
    public bool AnimationsEnabled { get; set; } = true;
    public bool AutomaticUiScalingEnabled { get; set; } = true;
    public bool PerformanceModeEnabled { get; set; }
    public bool UseCpuScreenProcessing
    {
        get => _useCpuScreenProcessing;
        set => _useCpuScreenProcessing = value;
    }
    public bool AutoConnectLastServer { get; set; }
    public bool CloseApplicationOnWindowClose { get; set; }
    public Guid? LastServerInstanceId { get; set; }
    public string? LastServerAddress { get; set; }

    public bool ShowChannels { get; set; } = true;
    public bool ShowParticipants { get; set; } = true;
    public bool PreferParticipantsWhenNarrow { get; set; }
    public bool CatalogCardsView { get; set; }

    /// <summary>Stores the application text scale as a percentage of the default readable size.</summary>
    public int UiTextScalePercent { get; set; } = 100;

    /// <summary>Stores the chat message text scale independently from the application chrome.</summary>
    public int ChatTextScalePercent { get; set; } = 100;

    /// <summary>Stores the icon scale used by the desktop shell.</summary>
    public int IconScalePercent { get; set; } = 100;

    /// <summary>Stores the spacing density scale used by the desktop shell.</summary>
    public int SpacingScalePercent { get; set; } = 100;

    public double ChannelPanelWidth { get; set; } = 238;
    public double ParticipantPanelWidth { get; set; } = 248;
    public double MediaChatPanelWidth { get; set; } = 330;
    public HashSet<string> ServersWithDecorationDisabled { get; set; } = [];
    public Dictionary<string, bool> ParticipantsVisibilityByServer { get; set; } = new(StringComparer.Ordinal);
    public HashSet<Guid> NewsFeedDisabledServerInstanceIds { get; set; } = [];
    public Dictionary<Guid, Guid[]> RecentServerEmojiIds { get; set; } = [];
    public Dictionary<string, string> DismissedUpdates { get; set; } = new(StringComparer.Ordinal);
    public bool IsNewsFeedEnabled(ServerContext context)
    {
        return !NewsFeedDisabledServerInstanceIds.Contains(context.InstanceId);
    }

    public void SetNewsFeedEnabled(ServerContext context, bool enabled)
    {
        if (enabled) NewsFeedDisabledServerInstanceIds.Remove(context.InstanceId);
        else NewsFeedDisabledServerInstanceIds.Add(context.InstanceId);
        Save();
    }

    public bool IsServerDecorationEnabled(ServerContext context)
    {
        return !ServersWithDecorationDisabled.Contains(ServerDecorationKey(context));
    }

    public void SetServerDecorationEnabled(ServerContext context, bool enabled)
    {
        var key = ServerDecorationKey(context);
        if (enabled) ServersWithDecorationDisabled.Remove(key);
        else ServersWithDecorationDisabled.Add(key);
        Save();
    }

    public bool IsParticipantsVisible(ServerContext context)
    {
        return ParticipantsVisibilityByServer.GetValueOrDefault(ServerDecorationKey(context), ShowParticipants);
    }

    public void SetParticipantsVisible(ServerContext context, bool visible)
    {
        ParticipantsVisibilityByServer[ServerDecorationKey(context)] = visible;
        Save();
    }

    /// <summary>Removes settings for a locally forgotten server while retaining shared preferences.</summary>
    internal void ForgetServer(ServerTrustPin pin)
    {
        var key = ServerDecorationKey(pin.Address, pin.InstanceId);
        var changed = ServersWithDecorationDisabled.Remove(key);
        changed |= ParticipantsVisibilityByServer.Remove(key);
        changed |= NewsFeedDisabledServerInstanceIds.Remove(pin.InstanceId);
        changed |= RecentServerEmojiIds.Remove(pin.InstanceId);
        foreach (var update in DismissedUpdates.Keys.Where(updateKey =>
                     updateKey.StartsWith(pin.InstanceId.ToString("N") + "/", StringComparison.Ordinal)).ToArray())
            changed |= DismissedUpdates.Remove(update);
        if (LastServerInstanceId == pin.InstanceId)
        {
            LastServerInstanceId = null;
            LastServerAddress = null;
            changed = true;
        }
        if (changed) Save();
    }

    private static string ServerDecorationKey(ServerContext context)
        => ServerDecorationKey(context.ServerAddress, context.InstanceId);

    private static string ServerDecorationKey(Uri address, Guid instanceId)
    {
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(
                $"{ServerContext.NormalizeAddress(address).AbsoluteUri}|{instanceId:D}")));
    }

    public static DesktopShellPreferences Load()
    {
        var preferences = DesktopJsonFile.Read<DesktopShellPreferences>(FilePath, RokatDesktopJsonContext.Default.DesktopShellPreferences) ??
                          new DesktopShellPreferences();
        preferences.ThemeId = DesktopThemeOption.All.FirstOrDefault(theme => theme.Id == preferences.ThemeId)?.Id
                              ?? DesktopThemeOption.Nox.Id;
        preferences.ElementCornerRadius =
            Math.Clamp(preferences.ElementCornerRadius, 0, MaximumElementCornerRadius);
        preferences.ChannelPanelWidth = ClampWidth(preferences.ChannelPanelWidth, 238);
        preferences.ParticipantPanelWidth = ClampWidth(preferences.ParticipantPanelWidth, 248);
        preferences.MediaChatPanelWidth = double.IsFinite(preferences.MediaChatPanelWidth)
            ? Math.Clamp(preferences.MediaChatPanelWidth, 280, 480)
            : 330;
        preferences.UiTextScalePercent = ClampPercent(preferences.UiTextScalePercent, 80, 140, 100);
        preferences.ChatTextScalePercent = ClampPercent(preferences.ChatTextScalePercent, 80, 160, 100);
        preferences.IconScalePercent = ClampPercent(preferences.IconScalePercent, 80, 140, 100);
        preferences.SpacingScalePercent = ClampPercent(preferences.SpacingScalePercent, 80, 130, 100);
        if (preferences.AutomaticUiScalingEnabled)
        {
            preferences.UiTextScalePercent = 100;
            preferences.ChatTextScalePercent = 100;
            preferences.IconScalePercent = 100;
            preferences.SpacingScalePercent = 100;
        }

        preferences.ServersWithDecorationDisabled ??= [];
        preferences.ParticipantsVisibilityByServer ??= new Dictionary<string, bool>(StringComparer.Ordinal);
        preferences.NewsFeedDisabledServerInstanceIds ??= [];
        preferences.RecentServerEmojiIds ??= [];
        preferences.DismissedUpdates ??= new Dictionary<string, string>(StringComparer.Ordinal);
        return preferences;
    }

    internal void ScheduleSave()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _saveTimer.Tick += (_, _) => QueueSnapshot();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    internal Task FlushAsync()
    {
        if (_saveTimer?.IsEnabled == true) QueueSnapshot();
        return _pendingWrite;
    }

    internal void FlushForShutdown()
    {
        // OS shutdown can bypass the asynchronous tray exit path.
        if (_saveTimer?.IsEnabled != true && _pendingWrite.IsCompleted) return;
        _saveTimer?.Stop();
        Save();
    }

    private void QueueSnapshot()
    {
        _saveTimer!.Stop();
        var snapshot = (DesktopShellPreferences)MemberwiseClone();
        snapshot.ServersWithDecorationDisabled = [.. ServersWithDecorationDisabled];
        snapshot.ParticipantsVisibilityByServer = new(ParticipantsVisibilityByServer, StringComparer.Ordinal);
        snapshot.NewsFeedDisabledServerInstanceIds = [.. NewsFeedDisabledServerInstanceIds];
        snapshot.RecentServerEmojiIds = new(RecentServerEmojiIds);
        snapshot.DismissedUpdates = new(DismissedUpdates, StringComparer.Ordinal);
        var path = FilePath;
        var revision = Interlocked.Increment(ref _revision);
        var previous = _pendingWrite;
        _pendingWrite = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            lock (_writeGate)
                if (revision == Volatile.Read(ref _revision)) snapshot.Write(path);
        });
    }

    public void Save()
    {
        // An immediate save includes current slider values and supersedes any older snapshot.
        Interlocked.Increment(ref _revision);
        lock (_writeGate) Write(FilePath);
    }

    private void Write(string path)
    {
        try
        {
            DesktopJsonFile.Write(path, this, RokatDesktopJsonContext.Default.DesktopShellPreferences);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(exception, "SaveDesktopShellPreferences");
        }
    }

    private static double ClampWidth(double value, double fallback)
    {
        return double.IsFinite(value) ? Math.Clamp(value, 180, 360) : fallback;
    }

    private static int ClampPercent(int value, int minimum, int maximum, int fallback)
    {
        return value is >= 1 and <= 1000 ? Math.Clamp(value, minimum, maximum) : fallback;
    }
}
