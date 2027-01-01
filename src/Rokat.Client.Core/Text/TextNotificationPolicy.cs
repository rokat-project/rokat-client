using Rokat.Client.Core.Audio;

namespace Rokat.Client.Core.Text;

/// <summary>Applies the effective channel mode and global restrictions to new-message alerts.</summary>
public sealed class TextNotificationPolicy(Guid userId)
{
    public bool DoNotDisturb { get; set; }
    public DeviceNotificationMode DeviceMode { get; private set; } = DeviceNotificationMode.ActiveDeviceOnly;
    public bool IsActiveDevice { get; private set; } = true;

    /// <summary>Applies this device's server-saved routing mode and latest activity selection.</summary>
    public void SetDeviceRouting(DeviceNotificationMode mode, bool isActiveDevice)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        DeviceMode = mode;
        IsActiveDevice = isActiveDevice;
    }

    private readonly
        System.Collections.Concurrent.ConcurrentDictionary<(TextContextKey Context, Guid? ChannelId),
            TextNotificationMode> _settings = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(TextContextKey Context, Guid ChannelId), Guid>
        _parents = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(TextContextKey Context, Guid ScopeId), byte>
        _muted = new();

    public void SetParentScope(TextContextKey context, Guid topicId, Guid forumId)
    {
        _parents[(context, topicId)] = forumId;
    }

    public void RemoveParentScope(TextContextKey context, Guid topicId)
    {
        _parents.TryRemove((context, topicId), out _);
    }

    internal IEnumerable<Guid> GetTopicScopes(TextContextKey context, Guid? forumId)
    {
        return _parents.Where(entry => entry.Key.Context == context && (forumId is null || entry.Value == forumId))
            .Select(entry => entry.Key.ChannelId);
    }

    public void Set(TextContextKey context, Guid? channelId, TextNotificationMode mode)
    {
        _settings[(context, channelId)] = mode;
    }

    public void Clear(TextContextKey context, Guid channelId)
    {
        _settings.TryRemove((context, channelId), out _);
    }

    public void SetMuted(TextContextKey context, Guid scopeId, bool isMuted)
    {
        if (scopeId == Guid.Empty) throw new ArgumentException("A scope identity is required.", nameof(scopeId));
        if (isMuted) _muted[(context, scopeId)] = 0;
        else _muted.TryRemove((context, scopeId), out _);
    }

    /// <summary>Returns whether a scope is muted itself or inherits a muted parent forum.</summary>
    public bool IsMuted(TextContextKey context, Guid channelId) => ResolveMute(context, channelId);

    public bool ShouldNotify(TextContextKey context, MessageDto message, bool isReplay, bool isDuplicate,
        bool channelOpen, bool canRead, bool? notificationTarget = null)
    {
        if (DeviceMode == DeviceNotificationMode.Disabled ||
            !(notificationTarget ?? ShouldRouteToThisDevice(DeviceMode, IsActiveDevice))) return false;
        if (!CanDeliver(message, isReplay, isDuplicate, channelOpen, canRead) || ResolveMute(context, message.ChannelId))
            return false;
        return Resolve(context, message.ChannelId) switch
        {
            TextNotificationMode.AllMessages => true,
            TextNotificationMode.MentionsOnly => MentionsCurrentUser(message),
            _ => false
        };
    }

    private bool ResolveMute(TextContextKey context, Guid channelId)
    {
        HashSet<Guid>? visited = null;
        while (true)
        {
            if (_muted.ContainsKey((context, channelId))) return true;
            if (!_parents.TryGetValue((context, channelId), out var parent)) return false;
            if (!(visited ??= []).Add(channelId)) return true;
            channelId = parent;
        }
    }

    /// <summary>Decides if a message alert should be shown on a device for the selected routing mode.</summary>
    public static bool ShouldRouteToThisDevice(DeviceNotificationMode mode, bool isActiveDevice) =>
        mode is DeviceNotificationMode.AllDevices or DeviceNotificationMode.ThisDeviceOnly ||
        mode == DeviceNotificationMode.ActiveDeviceOnly && isActiveDevice;

    private bool MentionsCurrentUser(MessageDto message)
    {
        return message.MentionedProfileIds?.Contains(userId) == true;
    }

    public AppSound GetSound(MessageDto message)
    {
        return MentionsCurrentUser(message) ||
               message.ReplyPreview is { IsUnavailable: false, AuthorId: { } authorId } && authorId == userId
            ? AppSound.Mention
            : AppSound.Message;
    }

    private bool CanDeliver(MessageDto message, bool isReplay, bool isDuplicate, bool channelOpen, bool canRead)
    {
        return !DoNotDisturb && message.AuthorId != userId && !message.IsDeleted && !isReplay && !isDuplicate &&
               !channelOpen && canRead;
    }

    /// <summary>Resolves a channel override before the inherited server default.</summary>
    public TextNotificationMode Resolve(TextContextKey context, Guid channelId)
    {
        HashSet<Guid>? visited = null;
        while (_parents.TryGetValue((context, channelId), out var parent))
        {
            if (!(visited ??= []).Add(channelId)) return TextNotificationMode.Nothing;
            channelId = parent;
        }

        return _settings.TryGetValue((context, channelId), out var channel)
            ? channel
            : _settings.GetValueOrDefault((context, null), TextNotificationMode.MentionsOnly);
    }
}

/// <summary>Selects which incoming messages can raise a banner and play a sound.</summary>
public enum TextNotificationMode
{
    MentionsOnly = 0,
    AllMessages = 1,
    Nothing = 2
}
