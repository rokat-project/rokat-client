using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.ViewModels.Administration;
using Rokat.Desktop.Views.Profile;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Presents server-fetched bot consent without exposing operator credentials to the desktop.</summary>
public sealed partial class BotIntegrationsView : UserControl
{
    private readonly record struct FocusRoute(bool IsWebhookWorkspace, bool ShowBotEditor, bool ShowWebhookEditor,
        string BotEditorTab, bool HasManifest, Guid? SelectedIntegrationId, Guid? SelectedWebhookId);

    private sealed record ListReturnPoint(Vector Offset, Guid? ItemId);

    private BotIntegrationsViewModel? _model;
    private readonly Func<string, Task<bool>> _writeClipboardText;
    private readonly Func<Func<bool>, CancellationToken,
        Task<(ProfileAvatarContent Content, ProfileCropDto Crop)?>>
        _pickWebhookAvatar;
    private CancellationTokenSource? _viewLifetime;
    private FocusRoute? _focusRoute;
    private ListReturnPoint? _botListReturnPoint;
    private ListReturnPoint? _webhookListReturnPoint;

    public BotIntegrationsView()
    {
        _writeClipboardText = this.TryWriteClipboardTextAsync;
        _pickWebhookAvatar = PickWebhookAvatarAsync;
        InitializeComponent();
        this.ObserveAttachedDataContext<BotIntegrationsViewModel>(ObserveModel);
    }

    private void ObserveModel(BotIntegrationsViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        DetachModel();
        _model = model;
        if (model is null) return;
        model.SetClipboardWriter(_writeClipboardText);
        _viewLifetime = new CancellationTokenSource();
        model.SetWebhookAvatarPicker(_pickWebhookAvatar);
        model.PropertyChanged += OnModelPropertyChanged;
        SynchronizeRoute();
    }

    private void DetachModel()
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.ClearClipboardWriter(_writeClipboardText);
            _model.ClearWebhookAvatarPicker(_pickWebhookAvatar);
        }
        _viewLifetime?.Cancel();
        _viewLifetime?.Dispose();
        _viewLifetime = null;
        _model = null;
        _focusRoute = null;
        _botListReturnPoint = null;
        _webhookListReturnPoint = null;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _model) || _model is not { } model) return;
        switch (args.PropertyName)
        {
            case nameof(BotIntegrationsViewModel.HasPendingEditorDiscard)
                when model.HasPendingEditorDiscard:
                FocusControl("KeepIntegrationDraftButton");
                break;
            case nameof(BotIntegrationsViewModel.HasWebhookEndpoint)
                when model.HasWebhookEndpoint:
                FocusControl("WebhookEndpointPanel");
                break;
            default:
                SynchronizeRoute();
                break;
        }
    }

    private void SynchronizeRoute()
    {
        if (_model is not { } model) return;
        var route = new FocusRoute(model.IsWebhookWorkspace, model.ShowBotEditor, model.ShowWebhookEditor,
            model.BotEditorTab, model.HasManifest, model.SelectedIntegration?.Id, model.SelectedWebhook?.Id);
        if (_focusRoute == route) return;
        var previous = _focusRoute;
        _focusRoute = route;

        if (previous is null)
        {
            if (IsEditor(route) && (route.SelectedIntegrationId is not null || route.SelectedWebhookId is not null))
                FocusEditorHeader(model);
            else
                FocusCurrentRoute(model);
            return;
        }

        var wasEditor = IsEditor(previous.Value);
        var isEditor = IsEditor(route);
        switch (wasEditor, isEditor)
        {
            case (false, true):
                if (previous.Value.IsWebhookWorkspace == route.IsWebhookWorkspace)
                    CaptureListReturnPoint(route);
                if (route.SelectedIntegrationId is not null || route.SelectedWebhookId is not null)
                    FocusEditorHeader(model);
                else
                    FocusCurrentRoute(model);
                return;
            case (true, false):
                {
                    if (GetListReturnPoint(route.IsWebhookWorkspace) is { } returnPoint)
                        RestoreListReturnPoint(route, route.IsWebhookWorkspace, returnPoint);
                    else
                        FocusListHeading(route.IsWebhookWorkspace);
                    return;
                }
        }

        var selectedItemChanged = previous.Value.SelectedIntegrationId != route.SelectedIntegrationId ||
                                 previous.Value.SelectedWebhookId != route.SelectedWebhookId;
        var workspaceChanged = previous.Value.IsWebhookWorkspace != route.IsWebhookWorkspace;
        if (!isEditor)
        {
            if (workspaceChanged) FocusListHeading(route.IsWebhookWorkspace);
            return;
        }

        if (selectedItemChanged || workspaceChanged)
        {
            FocusEditorHeader(model);
            return;
        }

        FocusCurrentRoute(model);
    }

    private void CaptureListReturnPoint(FocusRoute route)
    {
        var point = new ListReturnPoint(WorkspaceScroll.Offset,
            route.IsWebhookWorkspace ? route.SelectedWebhookId : route.SelectedIntegrationId);
        if (route.IsWebhookWorkspace) _webhookListReturnPoint = point;
        else _botListReturnPoint = point;
    }

    private ListReturnPoint? GetListReturnPoint(bool isWebhookList)
    {
        return isWebhookList ? _webhookListReturnPoint : _botListReturnPoint;
    }

    private void RestoreListReturnPoint(FocusRoute route, bool isWebhookList, ListReturnPoint returnPoint)
    {
        if (_viewLifetime is not { } lifetime) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(lifetime, _viewLifetime) || route != _focusRoute) return;
            WorkspaceScroll.Offset = returnPoint.Offset;
            var target = ListFocusTarget(isWebhookList, returnPoint.ItemId);
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private Control ListFocusTarget(bool isWebhookList, Guid? itemId)
    {
        Control heading = isWebhookList ? WebhooksListHeading : BotsListHeading;
        if (itemId is not { } id) return heading;

        var list = isWebhookList ? WebhookListItems : BotListItems;
        return list.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => isWebhookList
            ? button.DataContext is IncomingWebhookItem webhook && webhook.Id == id
            : button.DataContext is BotIntegrationItem bot && bot.Id == id) ?? heading;
    }

    private void FocusEditorHeader(BotIntegrationsViewModel model)
    {
        var target = model.ShowBotEditor
            ? model.ShowBotTabs ? "BotEditorHeading" : "BotInstallationHeading"
            : model.HasSelectedWebhook ? "WebhookEditorHeading" : "NewWebhookEditorHeading";
        FocusControl(target, true);
    }

    private void FocusCurrentRoute(BotIntegrationsViewModel model)
    {
        var target = model.ShowInstallationLink ? "InstallationUrlInput" :
            model.ShowWebhookEditor ? model.HasSelectedWebhook ? "WebhookEditorHeading" : "WebhookNameInput" :
            model.ShowBotOverview ? "BotDisplayNameInput" :
            model.ShowBotAccess ? "BotAccessHeading" :
            model.ShowBotCommands ? "BotCommandsHeading" :
            model.IsWebhookWorkspace ? "WebhooksListHeading" : "BotsListHeading";
        FocusControl(target, true);
    }

    private void FocusListHeading(bool isWebhookList)
    {
        FocusControl(isWebhookList ? "WebhooksListHeading" : "BotsListHeading", true);
    }

    private static bool IsEditor(FocusRoute route)
    {
        return route.ShowBotEditor || route.ShowWebhookEditor;
    }

    private void FocusControl(string name, bool resetScroll = false)
    {
        if (_viewLifetime is not { } lifetime) return;
        var route = _focusRoute;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(lifetime, _viewLifetime) || route != _focusRoute ||
                this.FindControl<Control>(name) is not { } target) return;
            if (resetScroll) WorkspaceScroll.Offset = default;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private async Task<(ProfileAvatarContent Content, ProfileCropDto Crop)?> PickWebhookAvatarAsync(
        Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return null;
        var viewToken = _viewLifetime?.Token ?? new CancellationToken(true);
        using var pickerLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, viewToken);
        var token = pickerLifetime.Token;
        token.ThrowIfCancellationRequested();
        var file = await window.OpenSingleFileAsync(null,
            token, [new FilePickerFileType("PNG, JPEG, WebP, GIF")
                { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }]);
        if (file is null) return null;

        ProfileAvatarContent content;
        if (!isCurrent()) return null;
        token.ThrowIfCancellationRequested();
        await using (var stream = await file.OpenReadAsync())
        {
            if (!isCurrent()) return null;
            content = await AvatarImageProcessor.CreateUploadAsync(stream, token);
        }

        if (!isCurrent()) return null;
        token.ThrowIfCancellationRequested();
        var crop = await this.EditImageCropAsync(content, new ProfileCropDto(), viewToken, canOpen: isCurrent,
            token: token);
        token.ThrowIfCancellationRequested();
        return crop is null || !isCurrent() ? null : (content, crop);
    }
}
