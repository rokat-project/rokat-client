using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Client.Application.Diagnostics;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Reuses the profile image pipeline for webhook authors and discards late previews from another selection.</summary>
public sealed partial class BotIntegrationsViewModel
{
    private Func<Func<bool>, CancellationToken,
        Task<(ProfileAvatarContent Content, ProfileCropDto Crop)?>>? _webhookAvatarPicker;
    private long _webhookAvatarPickerRevision;
    private long _webhookAvatarOperationRevision;

    [RelayCommand(CanExecute = nameof(CanRemoveWebhookAvatar))]
    private Task RemoveWebhookAvatarAsync()
    {
        return SelectedWebhook is { } selected && CanRemoveWebhookAvatar
            ? UpdateWebhookAvatarAsync(selected.Id, null, null, true)
            : Task.CompletedTask;
    }

    private void ShowWebhookAvatarFailure()
    {
        Error = TextValue.Resource("ProfileAvatarInvalid");
    }

    internal void SetWebhookAvatarPicker(
        Func<Func<bool>, CancellationToken,
            Task<(ProfileAvatarContent Content, ProfileCropDto Crop)?>>? picker)
    {
        if (ReferenceEquals(_webhookAvatarPicker, picker)) return;
        _webhookAvatarPicker = picker;
        _webhookAvatarPickerRevision++;
    }

    internal void ClearWebhookAvatarPicker(
        Func<Func<bool>, CancellationToken,
            Task<(ProfileAvatarContent Content, ProfileCropDto Crop)?>> picker)
    {
        if (ReferenceEquals(_webhookAvatarPicker, picker)) SetWebhookAvatarPicker(null);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ChooseWebhookAvatarAsync()
    {
        if (!CanEdit || SelectedWebhook is not { } selected || _webhookAvatarPicker is not { } picker) return;
        var webhookId = selected.Id;
        var pickerRevision = _webhookAvatarPickerRevision;
        var operationRevision = _webhookAvatarOperationRevision;
        var visibilityRevision = _visibilityRevision;
        var token = _lifetime.Token;
        if (!IsCurrent()) return;

        try
        {
            var result = await picker(IsCurrent, token);
            token.ThrowIfCancellationRequested();
            if (result is not { } image || !IsCurrent()) return;
            await UpdateWebhookAvatarAsync(webhookId, image.Content, image.Crop, false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (IsCurrent()) ShowWebhookAvatarFailure();
        }

        return;

        bool IsCurrent() => !_disposed && CanEdit && _visible && ShowWebhookEditor &&
                            SelectedWebhook?.Id == webhookId &&
                            _visibilityRevision == visibilityRevision &&
                            _webhookAvatarOperationRevision == operationRevision &&
                            _webhookAvatarPickerRevision == pickerRevision &&
                            ReferenceEquals(_webhookAvatarPicker, picker);
    }

    public Services.Profiles.AvatarImageItem WebhookAvatar { get; } = new();
    private long _webhookAvatarRevision;

    private async Task LoadWebhookAvatarAsync(IncomingWebhookDto? source)
    {
        var revision = ++_webhookAvatarRevision;
        WebhookAvatar.SetContent(null);
        WebhookAvatar.SetCrop(null);
        if (source?.HasAvatar != true || _profiles is null || !CanManage) return;
        try
        {
            var avatar = await ExecuteAsync((address, token, ct) =>
                _api.GetIncomingWebhookAvatarAsync(address, token, source.Id, ct), _lifetime.Token);
            if (!avatar.HasAvatar || avatar.ProfileId != source.ProfileId ||
                revision != _webhookAvatarRevision || SelectedWebhook?.Id != source.Id || !CanManage) return;
            var content = await ExecuteAsync((address, token, ct) =>
                _profiles.GetAvatarAsync(address, token, source.ProfileId, avatar.AvatarVersion, ct), _lifetime.Token);
            if (revision != _webhookAvatarRevision || SelectedWebhook?.Id != source.Id || !CanManage) return;
            WebhookAvatar.SetCrop(avatar.AvatarCrop);
            WebhookAvatar.SetContent(content);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "WebhookAvatarPreview");
        }
    }

    private Task UpdateWebhookAvatarAsync(Guid id, ProfileAvatarContent? content, ProfileCropDto? crop, bool remove)
    {
        return RunAsync(async ct =>
        {
            if (SelectedWebhook?.Source is not { } source || source.Id != id) return;
            var digest = content is null
                ? ""
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Bytes));
            var requestId = _attempts.GetOrCreate("webhook.avatar",
                new BotWebhookAvatarFingerprint(source.Id, source.ProfileVersion, digest, crop, remove),
                RokatDesktopJsonContext.Default.BotWebhookAvatarFingerprint);
            var result = await ExecuteAsync((a, t, c) => _api.UpdateIncomingWebhookAvatarAsync(a, t, source.Id,
                requestId, source.ProfileVersion, content, crop, remove, c), ct);
            if (SelectedWebhook?.Id != id) return;
            SetWebhook(source with
            {
                AvatarVersion = result.AvatarVersion,
                HasAvatar = result.HasAvatar,
                ProfileVersion = result.ProfileVersion
            }, true);
        });
    }

    private void ClearWebhookAvatar()
    {
        _webhookAvatarRevision++;
        WebhookAvatar.SetContent(null);
        WebhookAvatar.SetCrop(null);
    }
}
