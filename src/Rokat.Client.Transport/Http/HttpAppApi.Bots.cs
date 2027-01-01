using System.Net;
using System.Net.Http.Headers;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Contracts;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports bot consent, local administration and human command requests with the profile bearer.</summary>
public sealed partial class HttpAppApi : IBotApi
{
    public Task<BotInstallationIntentDto> CreateBotInstallationAsync(Uri address, string token,
        CreateBotInstallationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.CreateBotInstallationAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationIntentDto> GetBotInstallationIntentAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetBotInstallationIntentAsync(id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationIntentDto> ApproveBotInstallationAsync(Uri address, string token, Guid id,
        ApproveBotInstallationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.ApproveBotInstallationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationIntentDto> CancelBotInstallationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.CancelBotInstallationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<BotInstallationDto>> GetBotIntegrationsAsync(Uri address, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.ListBotInstallationsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> GetBotIntegrationAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetBotInstallationAsync(id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> UpdateBotIntegrationAsync(Uri address, string token, Guid id,
        UpdateBotInstallationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.UpdateBotInstallationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> UpdateBotLocalProfileAsync(Uri address, string token, Guid id,
        UpdateBotLocalProfileRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.RenameBotInstallationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> RefreshBotConfigurationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.BotRefreshConfigurationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> EnableBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.BotEnableAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInstallationDto> DisableBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.BotDisableAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task DeleteBotIntegrationAsync(Uri address, string token, Guid id,
        BotInstallationMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.DeleteBotInstallationAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<BotCommandCatalogEntryDto>> GetBotCommandsAsync(Uri address, string token, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.GetAvailableBotCommandsAsync(channelId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInteractionDto> InvokeBotCommandAsync(Uri address, string token, BotInteractionRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.InvokeBotCommandAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInteractionDto> GetBotInteractionAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetOwnBotInteractionAsync(id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInteractionDto> CancelBotInteractionAsync(Uri address, string token, Guid id,
        BotInteractionCancelRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.RequestBotInteractionCancellationAsync(id, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotInteractionDto> SubmitBotInteractionAsync(Uri address, string token, Guid id,
        BotInteractionSubmitRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.SubmitBotInteractionInputAsync(id, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BotSelectionPageDto> QueryBotSelectionsAsync(Uri address, string token,
        BotSelectionQueryRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.QueryBotSelectionOptionsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<RoleDto>> GetBotAssignableRolesAsync(Uri address, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetBotAssignableRolesAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }


    public Task<BotInteractionDto> InvokeBotComponentAsync(Uri address, string token,
        BotComponentInvokeRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.PostBotComponentsInvokeAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public async Task ReadBotMessageFileAsync(Uri address, string token, Guid resultId, Guid fileId, bool preview,
        Stream destination, long maximumBytes, CancellationToken cancellationToken = default)
    {
        ValidateAddress(address);
        ValidateAccessToken(token);
        if (maximumBytes <= 0 || resultId == Guid.Empty || fileId == Guid.Empty)
            throw new ArgumentException("Invalid result file.");
        var sourceUri = new Uri(address,
            $"/api/v1/bot-messages/{resultId:D}/files/{fileId:D}/" + (preview ? "preview" : "download"));
        await ReadFileCoreAsync(sourceUri, token, destination, maximumBytes, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ImageFileResponse> ReadBotMessageImageAsync(Uri address, string token, Guid resultId, Guid fileId,
        bool preview, long maximumBytes, string? entityTag, CancellationToken cancellationToken = default)
    {
        ValidateAddress(address);
        ValidateAccessToken(token);
        if (maximumBytes is <= 0 or > 64L * 1024 * 1024) throw new ArgumentException("Invalid image bound.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        using var response = await ReadReadyImageAsync(new Uri(address,
                $"/api/v1/bot-messages/{resultId:D}/files/{fileId:D}/" + (preview ? "preview" : "download")),
            token, entityTag, preview, timeout.Token);
        if (!response.IsSuccessStatusCode) throw await FileResponseErrorAsync(response, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maximumBytes)
            throw new AppApiException(AppApiError.InvalidResponse);
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        return new ImageFileResponse(null, await ReadImageContentAsync(source, response.Content.Headers.ContentLength,
            checked((int)maximumBytes), timeout.Token));
    }

    public async Task<int> ReadBotMessageFileRangeAsync(Uri address, string token, Guid resultId, Guid fileId,
        long totalLength, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ValidateAddress(address);
        ValidateAccessToken(token);
        var response = await ReadFileRangeCoreAsync(
            new Uri(address, $"/api/v1/bot-messages/{resultId:D}/files/{fileId:D}/download"), token,
            totalLength, offset, destination, cancellationToken).ConfigureAwait(false);
        return response.Count;
    }

    public async Task ReadBotMessageContentAsync(Uri address, string token, Guid resultId, Guid fileId,
        int? maximumLines,
        Stream destination, CancellationToken cancellationToken = default)
    {
        ValidateAddress(address);
        ValidateAccessToken(token);
        if (maximumLines is not null and not FileContentKinds.CollapsedLines and not FileContentKinds.ExpandedLines)
            throw new ArgumentException("Invalid result content limit.");
        var path = $"/api/v1/bot-messages/{resultId:D}/files/{fileId:D}/content" +
                   (maximumLines.HasValue ? $"?lines={maximumLines}" : "");
        await ReadFileContentCoreAsync(new Uri(address, path), token, maximumLines, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<IncomingWebhookDto>> GetIncomingWebhooksAsync(Uri address, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetAdminIntegrationsWebhooksAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IncomingWebhookSecretDto> CreateIncomingWebhookAsync(Uri address, string token,
        CreateIncomingWebhookRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.PostAdminIntegrationsWebhooksAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IncomingWebhookDto> UpdateIncomingWebhookAsync(Uri address, string token, Guid id,
        UpdateIncomingWebhookRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.PutAdminIntegrationsWebhooksIdAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IncomingWebhookSecretDto> RotateIncomingWebhookAsync(Uri address, string token, Guid id,
        BotResourceMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.PostAdminIntegrationsWebhooksIdRotateAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task DeleteIncomingWebhookAsync(Uri address, string token, Guid id,
        BotResourceMutationRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.DeleteAdminIntegrationsWebhooksIdAsync(request, id, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AutomationAvatarDto> GetIncomingWebhookAvatarAsync(Uri address, string token, Guid id,
        CancellationToken cancellationToken = default)
    {
        return InvokeGeneratedAsync(address, token,
            (client, ct) => client.GetAdminIncomingWebhooksIdAvatarAsync(id, ct), cancellationToken,
            MaximumAdministrationResponseBytes);
    }

    public async Task<AutomationAvatarDto> UpdateIncomingWebhookAvatarAsync(Uri address, string token, Guid id,
        Guid requestId, long expectedProfileVersion, ProfileAvatarContent? avatar, ProfileCropDto? crop,
        bool removeAvatar, CancellationToken cancellationToken = default)
    {
        ValidateAddress(address);
        ValidateAccessToken(token);
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(address, $"/api/v1/admin/incoming-webhooks/{id:D}/avatar"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(requestId.ToString("D")), "requestId");
        form.Add(new StringContent(expectedProfileVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "expectedProfileVersion");
        form.Add(new StringContent(removeAvatar ? "true" : "false"), "removeAvatar");
        if (crop is not null)
            form.Add(new StringContent(GeneratedApiJson.Serialize(crop)), "avatarCrop");
        if (avatar is not null)
        {
            var content = new ByteArrayContent(avatar.Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(avatar.ContentType);
            form.Add(content, "avatar", "avatar");
        }

        request.Content = form;
        return Deserialize<AutomationAvatarDto>(await ExecuteRequestAsync(request, httpClient,
            cancellationToken, cancellationToken));
    }
}
