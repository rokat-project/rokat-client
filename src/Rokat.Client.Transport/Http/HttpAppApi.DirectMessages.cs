using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Uses ordinary profile credentials to exchange opaque direct-message material.</summary>
public sealed partial class HttpAppApi
{
    public Task<DirectMessageCapabilityDto> DirectMessageCapabilitiesAsync(ServerContext context, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.GetDirectMessageCapabilitiesAsync(t), cancellationToken);

    public Task<DirectMessageInboxDto> DirectMessagePublishKeysAsync(ServerContext context, PublishDirectMessageKeysRequest request, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.PublishDirectMessageKeysAsync(request, t), cancellationToken);

    public Task<DirectMessagePeerDto> DirectMessagePeerAsync(ServerContext context, Guid userId, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.GetDirectMessagePeerAsync(userId, t), cancellationToken);

    public Task<DirectMessagePeerDto> DirectMessageBlockAsync(ServerContext context, Guid userId, SetDirectMessageBlockRequest request, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.SetDirectMessageBlockAsync(userId, request, t), cancellationToken);

    public Task<DirectMessageKeyBundleDto> DirectMessageClaimAsync(ServerContext context, Guid userId, ClaimDirectMessagePreKeyRequest request, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.ClaimDirectMessagePreKeyAsync(userId, request, t), cancellationToken);

    public Task<DirectMessageReceiptDto> DirectMessageSendAsync(ServerContext context, SendDirectMessageRequest request, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.SendDirectMessageAsync(request, t), cancellationToken);

    public Task<DirectMessagePageDto> DirectMessagePendingAsync(ServerContext context, Guid inboxId, long after, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.GetDirectMessagesAsync(inboxId, after, DirectMessageLimits.MaxPageSize, t), cancellationToken, 8 * 1024 * 1024);

    public Task<DirectMessageReceiptDto> DirectMessageAcknowledgeAsync(ServerContext context, Guid userId, Guid envelopeId, DirectMessageInboxRequest request, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.AcknowledgeDirectMessageAsync(userId, envelopeId, request, t), cancellationToken);

    public Task<DirectMessageReceiptDto> DirectMessageReceiptAsync(ServerContext context, Guid envelopeId, Guid inboxId, CancellationToken cancellationToken) =>
        InvokeAuthenticatedAsync(context.ServerAddress, RequireDirectMessageAccess(context),
            (c, t) => c.GetDirectMessageReceiptAsync(envelopeId, inboxId, t), cancellationToken);

    private static string RequireDirectMessageAccess(ServerContext context) =>
        context.SessionToken ?? throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionExpired);
}
