using Avalonia.Threading;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Starts chat and propagates a rejected session to the shell.</summary>
public sealed partial class TextChatViewModel
{
    internal ServerContext SessionContext { get; private set; }

    /// <summary>Rebinds the existing chat only after its credentials have been accepted.</summary>
    internal async Task ReconnectSessionAsync(ServerContext context, CancellationToken cancellationToken)
    {
        if (context.InstanceId != ContextKey.InstanceId || context.UserId != UserId ||
            context.ServerAddress != ServerAddress ||
            context.ServerIdentityKey != SessionContext.ServerIdentityKey || context.SessionToken is not { } token)
            throw new ArgumentException("The session must belong to this chat.", nameof(context));
        await ReconnectSessionAsync(token, cancellationToken).ConfigureAwait(true);
        _lifetimeToken.ThrowIfCancellationRequested();
        SessionContext = context;
    }

    public event Action<TextChatViewModel, string>? SessionRejected;

    private void OnProfileSessionRevoked(Client.Core.Text.TextChannelCoordinator coordinator, string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            ClearBotInteractionPresentation();
            SessionRejected?.Invoke(this, reason);
        });
    }

    /// <summary>Rebuilds chat and feature clients after an explicit connection creates a new session.</summary>
    public async Task ReconnectSessionAsync(string sessionToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _credentialGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (_appliedAccessToken == sessionToken) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                PauseMemberDirectory();
                PauseVoicePresence();
                _featureAccessToken = sessionToken;
                _fileTransfers.UpdateAccessToken(sessionToken);
                _voiceMessageTransfers?.UpdateAccessToken(sessionToken);
                Catalog?.UpdateAccessToken(sessionToken);
            }, DispatcherPriority.Default, linked.Token);
            await _coordinator.ReconnectAsync(sessionToken, linked.Token).ConfigureAwait(false);
            _appliedAccessToken = sessionToken;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                StartChannelFeatureLoad();
                RefreshManagementSelection();
                StartMemberDirectory();
                StartVoicePresence();
                StartBackgroundOperation(() => RefreshParticipantsAsync());
            }, DispatcherPriority.Default, linked.Token);
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsAvailable) return;
        await _coordinator.StartWithReconnectAsync(cancellationToken).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsAvailable = true;
            RefreshChannels();
            ApplySharedSnapshot();
            StartHistoryWarmup();
            StartMemberDirectory();
            StartVoicePresence();
        }, DispatcherPriority.Default, cancellationToken);
        _transientLoop = RefreshTransientStateAsync();
    }
}
