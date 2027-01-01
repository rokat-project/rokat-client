using System.Collections.Concurrent;
using Rokat.Client.Core;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Serilog;
using HttpAppApi = Rokat.Client.Transport.Http.HttpAppApi;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Manages local personal inboxes across all saved servers and uses their existing profile sessions.</summary>
public sealed partial class DirectMessageService : IAsyncDisposable
{
    private readonly DirectMessageLocalStore _store;
    private readonly ConcurrentDictionary<(Guid Instance, Guid Profile), Lazy<DirectMessageInbox>> _inboxes = new();
    private readonly CancellationTokenSource _lifetime = new();
    private volatile Task _load;
    private readonly HttpAppApi _api;
    private readonly ILogger _logger;
    private readonly TimeProvider _callClock;
    private readonly Func<string, string> _getText;
    private readonly Lock _lifecycleGate = new();
    private volatile IReadOnlyList<string> _storageWarnings = [];
    private bool _stopping;

    public DirectMessageService(HttpAppApi api, string dataDirectory, IProfileFileAccess profileFileAccess,
        ILogger? logger = null, Func<string, string>? getText = null)
        : this(api, dataDirectory, profileFileAccess, logger, TimeProvider.System, getText)
    {
    }

    internal DirectMessageService(HttpAppApi api, string dataDirectory, IProfileFileAccess profileFileAccess,
        ILogger? logger, TimeProvider callClock, Func<string, string>? getText)
    {
        _api = api;
        _logger = logger ?? Log.Logger;
        _callClock = callClock;
        _getText = getText ?? (key => key);
        _store = new DirectMessageLocalStore(dataDirectory, profileFileAccess);
        _load = Task.Run(LoadInboxesAsync);
    }

    private async Task LoadInboxesAsync()
    {
        var warnings = new List<string>();
        foreach (var result in await _store.LoadAllAsync(_lifetime.Token).ConfigureAwait(false))
        {
            if (result.Inbox is { } file)
                GetOrCreate(file.InstanceId, file.ProfileId, file.State);
            else
            {
                var name = Path.GetFileName(result.Path);
                warnings.Add($"Локальная переписка не загружена из файла {name}.");
                if (result.InstanceId != Guid.Empty && result.ProfileId != Guid.Empty)
                    GetOrCreate(result.InstanceId, result.ProfileId, DirectInboxState.New(string.Empty),
                        $"Corrupt direct-message inbox file: {name}");
            }
        }

        _storageWarnings = warnings;
    }

    public event Action? Changed;
    public event Action<DirectConversationKey>? TransferChanged;
    public event Action<DirectMessageArrival>? IncomingMessage;
    public event Action<DirectConversationKey>? ConversationDeleted;
    public IReadOnlyList<string> StorageWarnings => _storageWarnings;
    internal bool HasInitialLoadFailed => _load.IsFaulted;

    internal void RetryInitialLoad()
    {
        lock (_lifecycleGate)
        {
            if (!_stopping && _load.IsFaulted) _load = Task.Run(LoadInboxesAsync);
        }
    }

    public async Task AttachAsync(ServerContext context, CancellationToken token)
    {
        if (context.InstanceId == Guid.Empty || context.UserId == Guid.Empty || context.SessionToken is null) return;
        await _load.WaitAsync(token).ConfigureAwait(false);
        lock (_lifecycleGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_stopping, this);
            GetOrCreate(context.InstanceId, context.UserId, DirectInboxState.New(context.ServerName)).Attach(context);
        }
    }

    public void Detach(ServerContext context, bool transientSessionFailure = false)
    {
        if (_inboxes.TryGetValue((context.InstanceId, context.UserId), out var inbox))
            inbox.Value.Detach(context, transientSessionFailure);
    }

    public async Task<IReadOnlyList<DirectConversationOverview>> ConversationsAsync(CancellationToken token)
    {
        await _load.WaitAsync(token).ConfigureAwait(false);
        return (DirectConversationOverview[])[.. _inboxes.Values.SelectMany(inbox => inbox.Value.Conversations)];
    }

    public int ConversationCount => _inboxes.Values.Sum(inbox => inbox.Value.Conversations.Count());

    public async Task DeleteAllConversationsAsync(CancellationToken token)
    {
        await _load.WaitAsync(token).ConfigureAwait(false);
        await Task.WhenAll(_inboxes.Values.Select(inbox => inbox.Value.DeleteConversationsAsync(null, token)))
            .ConfigureAwait(false);
        if (StorageWarnings.Count != 0)
            throw new IOException("Some local direct-message histories could not be loaded.");
    }

    public Task DeleteConversationsAsync(IReadOnlyCollection<DirectConversationKey> keys, CancellationToken token) =>
        Task.WhenAll(keys.GroupBy(key => (key.InstanceId, key.ProfileId)).Select(group =>
            RequireInbox(group.First()).DeleteConversationsAsync(group.Select(key => key.PeerId).ToHashSet(), token)));

    public IReadOnlyList<DirectChatMessage> Messages(DirectConversationKey key, string search) =>
        RequireInbox(key).Messages(key.PeerId, search.Trim());

    internal DirectMessageHistorySnapshot MessageHistory(DirectConversationKey key) =>
        RequireInbox(key).MessageHistory(key.PeerId);

    internal TextNotification? GetNotification(DirectMessageArrival arrival) =>
        _inboxes.TryGetValue((arrival.Key.InstanceId, arrival.Key.ProfileId), out var inbox)
            ? inbox.Value.GetNotification(arrival.Key.PeerId, arrival.MessageId)
            : null;

    internal DirectFileNotification? GetFileOfferNotification(DirectConversationKey key) =>
        _inboxes.TryGetValue((key.InstanceId, key.ProfileId), out var inbox)
            ? inbox.Value.GetFileOfferNotification(key.PeerId)
            : null;

    internal bool CanKeepNotification(DirectMessageArrival arrival, bool allowRead = false) =>
        _inboxes.TryGetValue((arrival.Key.InstanceId, arrival.Key.ProfileId), out var inbox) &&
        inbox.Value.CanKeepNotification(arrival.Key.PeerId, arrival.MessageId, allowRead);

    internal bool CanNotifyInvitation(DirectConversationKey key) =>
        _inboxes.TryGetValue((key.InstanceId, key.ProfileId), out var inbox) &&
        inbox.Value.CanNotifyInvitation(key.PeerId);

    public async Task OpenAsync(ServerContext context, Guid peerId, string name, CancellationToken token)
    {
        if (peerId == Guid.Empty || peerId == context.UserId)
            throw new ArgumentException("Invalid personal recipient.");
        await AttachAsync(context, token).ConfigureAwait(false);
        await RequireInbox(new DirectConversationKey(context.InstanceId, context.UserId, peerId)).OpenAsync(peerId, name, token)
            .ConfigureAwait(false);
    }

    public Task ReadAsync(DirectConversationKey key, CancellationToken token) =>
        RequireInbox(key).ReadAsync(key.PeerId, token);

    public Task AllowReadReceiptsAsync(DirectConversationKey key, bool enabled, CancellationToken token) =>
        RequireInbox(key).AllowReadReceiptsAsync(key.PeerId, enabled, token);

    public Task MuteAsync(DirectConversationKey key, bool muted, CancellationToken token) =>
        RequireInbox(key).MuteAsync(key.PeerId, muted, token);

    public Task BlockAsync(DirectConversationKey key, bool blocked, CancellationToken token) =>
        RequireInbox(key).BlockAsync(key.PeerId, blocked, token);

    public Task VerifyAsync(DirectConversationKey key, string comparedEmoji, CancellationToken token) =>
        RequireInbox(key).VerifyAsync(key.PeerId, comparedEmoji, token);

    public Task VerifyFingerprintAsync(DirectConversationKey key, string comparedFingerprint, CancellationToken token) =>
        RequireInbox(key).VerifyFingerprintAsync(key.PeerId, comparedFingerprint, token);

    public Task SendAsync(DirectConversationKey key, DirectOperationKind kind, Guid messageId, string value,
        bool reactionPresent, CancellationToken token, Guid? replyToMessageId = null) =>
        RequireInbox(key).SendAsync(key.PeerId, kind, messageId, value, reactionPresent, token, replyToMessageId);

    public Task ToggleReactionAsync(DirectConversationKey key, Guid messageId, string emoji, CancellationToken token) =>
        RequireInbox(key).ToggleReactionAsync(key.PeerId, messageId, emoji, token);

    internal Task ReplyToNotificationAsync(DirectMessageArrival arrival, string text, CancellationToken token) =>
        RequireInbox(arrival.Key).ReplyToNotificationAsync(arrival.Key.PeerId, arrival.MessageId, text, token);

    public Task ActivateAsync(DirectConversationKey key, CancellationToken token) =>
        RequireInbox(key).ActivateAsync(token);

    public bool HasActiveFile => _inboxes.Values.Where(value => value.IsValueCreated).Any(value => value.Value.HasActiveFile);

    public DirectFileOverview? Transfer(DirectConversationKey key) => RequireInbox(key).Transfer(key.PeerId);

    public IReadOnlyList<DirectMessageSavedFile> SavedFiles(DirectConversationKey key) =>
        RequireInbox(key).SavedFiles(key.PeerId);

    public Task OfferFilesAsync(DirectConversationKey key, IReadOnlyList<string> paths, CancellationToken token) =>
        RequireInbox(key).OfferFilesAsync(key.PeerId, [.. paths], token);

    public Task AcceptFilesAsync(DirectConversationKey key, Guid transferId, string directory,
        IReadOnlyList<int> indices, CancellationToken token) =>
        RequireInbox(key).AcceptFilesAsync(key.PeerId, transferId, directory, [.. indices], token);

    public Task SkipFileAsync(DirectConversationKey key, Guid transferId, int index, CancellationToken token) =>
        RequireInbox(key).SkipFileAsync(key.PeerId, transferId, index, token);

    public Task CancelFileAsync(DirectConversationKey key, Guid transferId, bool reject, CancellationToken token) =>
        RequireInbox(key).CancelFileAsync(key.PeerId, transferId, reject, token);

    private DirectMessageInbox RequireInbox(DirectConversationKey key) =>
        _inboxes.TryGetValue((key.InstanceId, key.ProfileId), out var inbox)
            ? inbox.Value
            : throw new DirectMessageActionException("Профиль переписки недоступен.");

    private DirectMessageInbox GetOrCreate(Guid instanceId, Guid profileId, DirectInboxState initial,
        string? storageError = null) =>
        _inboxes.GetOrAdd((instanceId, profileId), _ => new Lazy<DirectMessageInbox>(() =>
            new DirectMessageInbox(instanceId, profileId, initial, _store, _api, _logger,
                () => Changed?.Invoke(), key => TransferChanged?.Invoke(key),
                arrival => IncomingMessage?.Invoke(arrival), key => ConversationDeleted?.Invoke(key),
                _lifetime.Token, storageError, ReceiveCallSignal, _getText, ReceiveInvitationChanged)
            {
                IsCallActive = () => Call is not null
            })).Value;

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleGate) _stopping = true;
        await _lifetime.CancelAsync();
        Task callCompletion;
        lock (_callGate) callCompletion = _activeCall?.Completion ?? Task.CompletedTask;
        try
        {
            await callCompletion.ConfigureAwait(false);
            await _load.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(_inboxes.Values.Select(inbox => inbox.Value.Completion)).ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }
}

/// <summary>Provides a user-facing direct-message failure without exposing crypto or transport details.</summary>
public sealed class DirectMessageActionException(string message) : Exception(message);
