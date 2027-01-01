using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Manages local incoming webhooks and briefly shows newly issued sending links.</summary>
public sealed partial class BotIntegrationsViewModel
{
    private Func<string, Task<bool>>? _writeClipboardText;

    private void ShowWebhookClipboardFailure()
    {
        Error = TextValue.Resource("UiCopyManually");
    }

    private void ShowWebhookCopied()
    {
        Error = string.Empty;
        Status = TextValue.Resource("UiCopied");
    }

    public ObservableCollection<IncomingWebhookItem> Webhooks { get; } = [];
    public ObservableCollection<BotChannelChoice> WebhookChannels { get; } = [];
    [ObservableProperty] public partial IncomingWebhookItem? SelectedWebhook { get; set; }
    [ObservableProperty] public partial BotChannelChoice? WebhookChannel { get; set; }
    [ObservableProperty] public partial string WebhookName { get; set; } = string.Empty;
    [ObservableProperty] public partial bool WebhookEnabled { get; set; } = true;
    [ObservableProperty] public partial bool WebhookAllowFiles { get; set; }
    [ObservableProperty] public partial bool WebhookAllowRichContent { get; set; }
    [ObservableProperty] public partial bool WebhookAllowMentions { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebhookHttpsNotice), nameof(WebhookHttpsNoticeText))]
    private bool? _incomingWebhooksEnabled;
    [ObservableProperty] public partial string WebhookIssuedEndpoint { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool WebhookDeletePending { get; private set; }
    [ObservableProperty] public partial bool WebhookRotatePending { get; private set; }
    [ObservableProperty] private partial bool WebhooksLoaded { get; set; }
    public bool HasWebhookEndpoint => WebhookIssuedEndpoint.Length > 0;
    public bool HasSelectedWebhook => SelectedWebhook is not null;
    public bool CanChooseWebhookChannel => CanEdit && !HasSelectedWebhook;
    public bool CanRemoveWebhookAvatar => CanEdit && SelectedWebhook?.Source.HasAvatar == true;
    public bool HasWebhooks => Webhooks.Count > 0;
    public bool ShowNoWebhooks => WebhooksLoaded && !HasWebhooks;
    public bool ShowWebhookHttpsNotice => IncomingWebhooksEnabled != true;
    public TextValue WebhookHttpsNoticeText => TextValue.Resource(IncomingWebhooksEnabled == false
        ? "BotWebhookHttpsUnavailableNotice" : "BotWebhookHttpsUnknownNotice");

    private bool HasWebhookDraftChanges => SelectedWebhook?.Source is { } source
        ? WebhookName.Trim() != source.Name || WebhookEnabled != source.Enabled ||
          WebhookAllowFiles != source.AllowFiles || WebhookAllowRichContent != source.AllowRichContent ||
          WebhookAllowMentions != source.AllowMentions
        : !string.IsNullOrWhiteSpace(WebhookName) || WebhookChannel is not null || WebhookAllowFiles ||
          WebhookAllowRichContent || WebhookAllowMentions;

    public bool CanSaveWebhook => CanEdit && HasWebhookDraftChanges && !string.IsNullOrWhiteSpace(WebhookName) &&
                                  (SelectedWebhook is not null || WebhookChannel is not null);

    internal void SetClipboardWriter(Func<string, Task<bool>>? writeClipboardText)
    {
        if (ReferenceEquals(_writeClipboardText, writeClipboardText)) return;
        _writeClipboardText = writeClipboardText;
        RefreshWebhookClipboardCommands();
    }

    internal void ClearClipboardWriter(Func<string, Task<bool>> writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) SetClipboardWriter(null);
    }

    private void RefreshWebhookClipboardCommands()
    {
        CopyWebhookEndpointCommand.NotifyCanExecuteChanged();
    }

    private bool CanCopyWebhookEndpoint => CanManage && HasWebhookEndpoint && _writeClipboardText is not null;

    [RelayCommand(CanExecute = nameof(CanCopyWebhookEndpoint), AllowConcurrentExecutions = true)]
    private Task CopyWebhookEndpointAsync()
    {
        if (!CanCopyWebhookEndpoint || _writeClipboardText is not { } writer) return Task.CompletedTask;
        var endpoint = WebhookIssuedEndpoint;
        return CopyEndpointToClipboardAsync(endpoint, writer);
    }

    private async Task CopyEndpointToClipboardAsync(string endpoint, Func<string, Task<bool>> writeClipboardText)
    {
        try
        {
            if (await writeClipboardText(endpoint) && IsCurrent()) ShowWebhookCopied();
        }
        catch
        {
            if (IsCurrent()) ShowWebhookClipboardFailure();
        }

        return;

        bool IsCurrent() => CanCopyWebhookEndpoint && ReferenceEquals(_writeClipboardText, writeClipboardText) &&
                            WebhookIssuedEndpoint == endpoint;
    }

    private void RefreshWebhookDraftState()
    {
        OnPropertyChanged(nameof(CanSaveWebhook));
        OnPropertyChanged(nameof(HasDraftChanges));
        NotifyWorkspace();
    }

    private void ApplyWebhookEditor(IncomingWebhookItem? value)
    {
        HideWebhookEndpoint();
        WebhookDeletePending = false;
        WebhookRotatePending = false;
        WebhookName = value?.Name ?? string.Empty;
        WebhookEnabled = value?.Source.Enabled ?? true;
        WebhookAllowFiles = value?.Source.AllowFiles ?? false;
        WebhookAllowRichContent = value?.Source.AllowRichContent ?? false;
        WebhookAllowMentions = value?.Source.AllowMentions ?? false;
        WebhookChannel = WebhookChannels.FirstOrDefault(channel => channel.Id == value?.Source.ChannelId);
        _ = LoadWebhookAvatarAsync(value?.Source);
        OnPropertyChanged(nameof(HasSelectedWebhook));
        OnPropertyChanged(nameof(CanSaveWebhook));
        OnPropertyChanged(nameof(CanChooseWebhookChannel));
        OnPropertyChanged(nameof(CanRemoveWebhookAvatar));
        RemoveWebhookAvatarCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task LoadWebhooksAsync()
    {
        return QueueEditorChange(() => _ = RunAsync(RefreshWebhooksAsync), HasWebhookDraftChanges)
            ? Task.CompletedTask
            : RunAsync(RefreshWebhooksAsync);
    }

    private async Task<IReadOnlyList<IncomingWebhookDto>> ReadWebhooksAsync(CancellationToken ct)
    {
        await RefreshWebhookAvailabilityAsync(ct);
        return await ExecuteAsync((a, t, c) => _api.GetIncomingWebhooksAsync(a, t, c), ct);
    }

    private async Task RefreshWebhooksAsync(CancellationToken ct) => ApplyWebhooks(await ReadWebhooksAsync(ct));

    private async Task RefreshWebhookAvailabilityAsync(CancellationToken ct)
    {
        try
        {
            var server = await _directory.GetServerInfoAsync(_client.Address, ct);
            IncomingWebhooksEnabled = server.IncomingWebhooksEnabled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ReadWebhookHttpsAvailability");
            IncomingWebhooksEnabled = null;
        }
    }

    private void ApplyWebhooks(IReadOnlyList<IncomingWebhookDto> items)
    {
        var selected = SelectedWebhook?.Id;
        _changingWebhookSelection = true;
        try
        {
            Webhooks.Clear();
            foreach (var item in items) Webhooks.Add(WebhookItem(item));
            PopulateWebhookChannels();
            SelectedWebhook = Webhooks.FirstOrDefault(item => item.Id == selected);
        }
        finally
        {
            _changingWebhookSelection = false;
        }

        ApplyWebhookEditor(SelectedWebhook);
        WebhooksLoaded = true;
        OnPropertyChanged(nameof(HasWebhooks));
        OnPropertyChanged(nameof(ShowNoWebhooks));
    }

    private void PopulateWebhookChannels()
    {
        var selected = WebhookChannel?.Id;
        WebhookChannels.Clear();
        foreach (var channel in _availableChannels.Where(channel => channel.Type == ChannelType.Text))
            WebhookChannels.Add(new BotChannelChoice(channel.Id, channel.Name, false));
        WebhookChannel = WebhookChannels.FirstOrDefault(channel => channel.Id == selected);
    }

    [RelayCommand]
    private void NewWebhook()
    {
        if (!CanEdit || QueueEditorChange(ResetWebhookEditor, HasWebhookDraftChanges)) return;
        ResetWebhookEditor();
    }

    private void ResetWebhookEditor()
    {
        IsWebhookEditorOpen = true;
        _attempts.Remove("webhook.create");
        _changingWebhookSelection = true;
        try
        {
            SelectedWebhook = null;
        }
        finally
        {
            _changingWebhookSelection = false;
        }

        ApplyWebhookEditor(null);
        ClearWebhookAvatar();
    }

    [RelayCommand]
    private Task SaveWebhookAsync()
    {
        return RunAsync(async ct =>
        {
            if (string.IsNullOrWhiteSpace(WebhookName) || SelectedWebhook is null && WebhookChannel is null) return;
            if (SelectedWebhook?.Source is { } selected)
            {
                var requestId = _attempts.GetOrCreate("webhook.edit", new BotWebhookUpdateFingerprint(selected.Id,
                        selected.Version, WebhookName, WebhookEnabled, WebhookAllowFiles,
                        WebhookAllowRichContent, WebhookAllowMentions),
                    RokatDesktopJsonContext.Default.BotWebhookUpdateFingerprint);
                var request = new UpdateIncomingWebhookRequest(requestId, selected.Version,
                    WebhookName.Trim(), WebhookEnabled, WebhookAllowFiles, WebhookAllowRichContent,
                    WebhookAllowMentions);
                SetWebhook(await ExecuteAsync(
                    (a, t, c) => _api.UpdateIncomingWebhookAsync(a, t, selected.Id, request, c),
                    ct));
            }
            else if (WebhookChannel is { } channel && !string.IsNullOrWhiteSpace(WebhookName))
            {
                var requestId = _attempts.GetOrCreate("webhook.create", new BotWebhookCreateFingerprint(channel.Id, WebhookName,
                        WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions),
                    RokatDesktopJsonContext.Default.BotWebhookCreateFingerprint);
                var request = new CreateIncomingWebhookRequest(requestId, channel.Id,
                    WebhookName.Trim(), WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions);
                var visibilityRevision = _visibilityRevision;
                var issued = await ExecuteAsync((a, t, c) => _api.CreateIncomingWebhookAsync(a, t, request, c), ct);
                SetWebhook(issued.Webhook);
                ShowWebhookEndpoint(issued, visibilityRevision);
            }

            Status = TextValue.Resource("UiChangesSaved");
        });
    }

    [RelayCommand]
    private void RequestRotateWebhook()
    {
        if (!CanEdit || !HasSelectedWebhook) return;
        WebhookDeletePending = false;
        WebhookRotatePending = true;
    }

    [RelayCommand]
    private void CancelRotateWebhook()
    {
        WebhookRotatePending = false;
    }

    [RelayCommand]
    private Task RotateWebhookAsync()
    {
        return RunAsync(async ct =>
        {
            if (!WebhookRotatePending || SelectedWebhook?.Source is not { } selected) return;
            var request = new BotResourceMutationRequest(
                _attempts.GetOrCreate("webhook.rotate", new BotInstallationVersionFingerprint(selected.Id, selected.Version),
                    RokatDesktopJsonContext.Default.BotInstallationVersionFingerprint),
                selected.Version);
            var visibilityRevision = _visibilityRevision;
            var issued = await ExecuteAsync((a, t, c) => _api.RotateIncomingWebhookAsync(a, t, selected.Id, request, c),
                ct);
            SetWebhook(issued.Webhook, true);
            ShowWebhookEndpoint(issued, visibilityRevision);
        });
    }

    [RelayCommand]
    private void RequestDeleteWebhook()
    {
        if (!CanEdit) return;
        WebhookRotatePending = false;
        WebhookDeletePending = HasSelectedWebhook;
    }

    [RelayCommand]
    private void CancelDeleteWebhook()
    {
        WebhookDeletePending = false;
    }

    [RelayCommand]
    private Task DeleteWebhookAsync()
    {
        return RunAsync(async ct =>
        {
            if (!WebhookDeletePending || SelectedWebhook?.Source is not { } selected) return;
            await _client.ExecuteAsync((_, a, t, c) => _api.DeleteIncomingWebhookAsync(a, t, selected.Id,
                new BotResourceMutationRequest(_attempts.GetOrCreate("webhook.delete",
                        new BotInstallationVersionFingerprint(selected.Id, selected.Version),
                        RokatDesktopJsonContext.Default.BotInstallationVersionFingerprint),
                    selected.Version), c), ct);
            _changingWebhookSelection = true;
            try
            {
                if (SelectedWebhook is { } item) Webhooks.Remove(item);
            }
            finally
            {
                _changingWebhookSelection = false;
            }

            ResetWebhookEditor();
            IsWebhookEditorOpen = false;
            OnPropertyChanged(nameof(HasWebhooks));
            OnPropertyChanged(nameof(ShowNoWebhooks));
        });
    }

    [RelayCommand]
    private void HideWebhookEndpoint()
    {
        WebhookIssuedEndpoint = string.Empty;
    }

    private void ShowWebhookEndpoint(IncomingWebhookSecretDto issued, long visibilityRevision)
    {
        if (!_visible || visibilityRevision != _visibilityRevision || !CanManage) return;
        if (!Uri.TryCreate(issued.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0)
        {
            HideWebhookEndpoint();
            Error = TextValue.Resource("BotWebhookHttpsRequired");
            return;
        }
        WebhookIssuedEndpoint = endpoint.AbsoluteUri;
    }

    private IncomingWebhookItem WebhookItem(IncomingWebhookDto source)
    {
        return new IncomingWebhookItem(source,
            _availableChannels.FirstOrDefault(channel => channel.Id == source.ChannelId)?.Name ??
            Strings.Get("BotWebhookChannelUnavailable"));
    }

    private void SetWebhook(IncomingWebhookDto source, bool preserveDraft = false)
    {
        var draft = (WebhookName, WebhookEnabled, WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions);
        var item = WebhookItem(source);
        _changingWebhookSelection = true;
        try
        {
            var existing = Webhooks.FirstOrDefault(row => row.Id == source.Id);
            if (existing is not null) Webhooks[Webhooks.IndexOf(existing)] = item;
            else Webhooks.Add(item);
            SelectedWebhook = item;
        }
        finally
        {
            _changingWebhookSelection = false;
        }

        ApplyWebhookEditor(item);
        if (preserveDraft)
            (WebhookName, WebhookEnabled, WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions) = draft;
        OnPropertyChanged(nameof(HasWebhooks));
        OnPropertyChanged(nameof(ShowNoWebhooks));
    }
}
