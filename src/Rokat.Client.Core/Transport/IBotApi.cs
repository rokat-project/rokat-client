using Rokat.Contracts;

namespace Rokat.Client.Core.Transport;

/// <summary>Installs external bots with an ordinary profile session and invokes explicitly selected commands.</summary>
public interface IBotApi
{
    Task<BotInstallationIntentDto> CreateBotInstallationAsync(Uri address, string token,
        CreateBotInstallationRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationIntentDto> GetBotInstallationIntentAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default);

    Task<BotInstallationIntentDto> ApproveBotInstallationAsync(Uri address, string token, Guid id,
        ApproveBotInstallationRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationIntentDto> CancelBotInstallationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BotInstallationDto>> GetBotIntegrationsAsync(Uri address, string token,
        CancellationToken cancellationToken = default);

    Task<BotInstallationDto> GetBotIntegrationAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default);

    Task<BotInstallationDto> UpdateBotIntegrationAsync(Uri address, string token, Guid id,
        UpdateBotInstallationRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationDto> UpdateBotLocalProfileAsync(Uri address, string token, Guid id,
        UpdateBotLocalProfileRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationDto> RefreshBotConfigurationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationDto> EnableBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default);

    Task<BotInstallationDto> DisableBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default);

    Task DeleteBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BotCommandCatalogEntryDto>> GetBotCommandsAsync(Uri address, string token, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<BotInteractionDto> InvokeBotCommandAsync(Uri address, string token, BotInteractionRequest request,
        CancellationToken cancellationToken = default);

    Task<BotInteractionDto> GetBotInteractionAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default);

    Task<BotInteractionDto> CancelBotInteractionAsync(Uri address, string token, Guid id,
        BotInteractionCancelRequest request, CancellationToken cancellationToken = default);

    Task<BotInteractionDto> SubmitBotInteractionAsync(Uri address, string token, Guid id,
        BotInteractionSubmitRequest request, CancellationToken cancellationToken = default);

    Task<BotSelectionPageDto> QueryBotSelectionsAsync(Uri address, string token,
        BotSelectionQueryRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoleDto>> GetBotAssignableRolesAsync(Uri address, string token,
        CancellationToken cancellationToken = default);


    Task<BotInteractionDto> InvokeBotComponentAsync(Uri address, string token, BotComponentInvokeRequest request,
        CancellationToken cancellationToken = default);

    Task ReadBotMessageFileAsync(Uri address, string token, Guid resultId, Guid fileId, bool preview,
        Stream destination, long maximumBytes, CancellationToken cancellationToken = default);

    Task<int> ReadBotMessageFileRangeAsync(Uri address, string token, Guid resultId, Guid fileId,
        long totalLength, long offset, Memory<byte> destination, CancellationToken cancellationToken = default);

    Task ReadBotMessageContentAsync(Uri address, string token, Guid resultId, Guid fileId, int? maximumLines,
        Stream destination, CancellationToken cancellationToken = default);

    Task<Files.ImageFileResponse> ReadBotMessageImageAsync(Uri address, string token, Guid resultId,
        Guid fileId, bool preview, long maximumBytes, string? entityTag, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IncomingWebhookDto>> GetIncomingWebhooksAsync(Uri address, string token,
        CancellationToken cancellationToken = default);

    Task<IncomingWebhookSecretDto> CreateIncomingWebhookAsync(Uri address, string token,
        CreateIncomingWebhookRequest request, CancellationToken cancellationToken = default);

    Task<IncomingWebhookDto> UpdateIncomingWebhookAsync(Uri address, string token, Guid id,
        UpdateIncomingWebhookRequest request, CancellationToken cancellationToken = default);

    Task<IncomingWebhookSecretDto> RotateIncomingWebhookAsync(Uri address, string token, Guid id,
        BotResourceMutationRequest request, CancellationToken cancellationToken = default);

    Task DeleteIncomingWebhookAsync(Uri address, string token, Guid id,
        BotResourceMutationRequest request, CancellationToken cancellationToken = default);

    Task<AutomationAvatarDto> GetIncomingWebhookAvatarAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default);

    Task<AutomationAvatarDto> UpdateIncomingWebhookAvatarAsync(Uri address, string token, Guid id, Guid requestId,
        long expectedProfileVersion, ProfileAvatarContent? avatar, ProfileCropDto? crop,
        bool removeAvatar, CancellationToken cancellationToken = default);
}
