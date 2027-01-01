using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns the tracked connection links panel and its create and revoke operations.</summary>
public sealed partial class ConnectionLinksViewModel : ObservableObject, IDisposable
{
    private static readonly IReadOnlyList<AdministrationFilterOption> LifetimeChoices =
    [
        new("day", "UiOneDay"), new("week", "UiOneWeek"),
        new("month", "TrackedLinkLifetimeMonth"), new("never", "TrackedLinkNoExpiry"),
        new("custom", "UiCustomDuration")
    ];

    private readonly AdministrationClient _client;
    private readonly ILogger _logger;
    private readonly Func<bool> _canEdit;
    private readonly Func<bool> _canManageLinks;
    private readonly Action<TextValue, bool> _setParentStatus;
    private readonly CancellationTokenSource _lifetime;
    private readonly bool _retainCreationResult;
    private readonly Func<string, Task>? _writeCreatedLink;
    private Func<string, Task<bool>>? _writeClipboardText;
    private CreateConnectionLinkRequest? _pendingLinkCreation;
    private int _page, _total;
    private bool _changingLifetime, _disposed, _visible;

    public ConnectionLinksViewModel(AdministrationClient client, ILogger logger, Func<bool> canEdit,
        Func<bool> canManageLinks, Action<TextValue, bool> setParentStatus, CancellationToken workspaceToken,
        bool retainCreationResult = false, Func<string, Task>? writeCreatedLink = null)
    {
        _client = client;
        _logger = logger;
        _canEdit = canEdit;
        _canManageLinks = canManageLinks;
        _setParentStatus = setParentStatus;
        _retainCreationResult = retainCreationResult;
        _writeCreatedLink = writeCreatedLink;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(workspaceToken);
        Token = _lifetime.Token;
        _client.StateChanged += OnClientStateChanged;
    }

    internal event EventHandler? ConnectionLinkCreated;
    public event EventHandler? AccessRevoked;
    public ObservableCollection<AdministrationConnectionLinkItem> ConnectionLinks { get; } = [];
    public IReadOnlyList<AdministrationFilterOption> ConnectionLinkLifetimeOptions => LifetimeChoices;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTrackedLinkRevocationVisible), nameof(TrackedLinkRevocationDescription))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmTrackedLinkRevocationCommand))]
    public partial AdministrationConnectionLinkItem? PendingTrackedLinkRevocation { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateTrackedLinkCommand), nameof(RevokeTrackedLinkCommand),
        nameof(ConfirmTrackedLinkRevocationCommand), nameof(PreviousLinksCommand), nameof(NextLinksCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectionLinkCustomLifetime), nameof(ConnectionLinkExpiresAtText),
        nameof(HasConnectionLinkExpiryPreview))]
    public partial AdministrationFilterOption? SelectedConnectionLinkLifetime { get; set; } = LifetimeChoices[1];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateTrackedLinkCommand))]
    public partial string ConnectionLinkName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateTrackedLinkCommand))]
    [NotifyPropertyChangedFor(nameof(ConnectionLinkExpiresAtText), nameof(HasConnectionLinkExpiryPreview), nameof(ShowNewLinkIcon))]
    public partial decimal? ConnectionLinkLifetimeHours { get; set; } = 168;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateTrackedLinkCommand))]
    [NotifyPropertyChangedFor(nameof(HasConnectionLinkExpiryPreview), nameof(ConnectionLinkExpiresAtText))]
    public partial bool ConnectionLinkNeverExpires { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNewLinkIcon))]
    public partial bool IsTrackedLinkFormOpen { get; private set; }
    public bool ShowNewLinkIcon => !IsTrackedLinkFormOpen;

    [RelayCommand]
    private void OpenTrackedLinkForm() => IsTrackedLinkFormOpen = true;

    [RelayCommand]
    private void CancelTrackedLinkForm() => ResetTrackedLinkForm();

    /// <summary>Clears the local link form when the settings workspace closes.</summary>
    internal void ResetTrackedLinkForm()
    {
        ConnectionLinkName = string.Empty;
        ConnectionLinkLifetimeHours = 168;
        ConnectionLinkNeverExpires = false;
        SynchronizeLifetime(168, false);
        _pendingLinkCreation = null;
        IsTrackedLinkFormOpen = false;
    }


    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyPublicConnectionLinkCommand))]
    public partial string PublicConnectionLink { get; private set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionLinkDialogStatus))]
    public partial TextValue Status { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCreatedConnectionLink), nameof(CreatedConnectionLinkName),
        nameof(ShowConnectionLinkCreationForm), nameof(ConnectionLinkDialogCloseText))]
    [NotifyCanExecuteChangedFor(nameof(CreateTrackedLinkCommand), nameof(CopyCreatedConnectionLinkCommand))]
    private partial TrackedConnectionLinkDto? CreatedConnectionLink { get; set; }

    public bool IsInitialized { get; private set; }
    public bool HasCreatedConnectionLink => CreatedConnectionLink is not null;
    public string? CreatedConnectionLinkName => CreatedConnectionLink?.Name;
    public bool HasConnectionLinkDialogStatus => CanManageConnectionLinks && !TextValue.IsEmpty(Status);
    public bool StatusIsError { get; private set; }
    public bool ShowConnectionLinkCreationForm => CanManageConnectionLinks && !HasCreatedConnectionLink;
    public TextValue ConnectionLinkDialogCloseText =>
        TextValue.Resource(HasCreatedConnectionLink ? "UiClose" : "Cancel");

    public bool CanEdit => !_disposed && !IsBusy && _canEdit();
    public bool CanManageConnectionLinks => !_disposed && _canManageLinks();
    public bool IsConnectionLinkCustomLifetime => SelectedConnectionLinkLifetime?.Id == "custom";
    public bool HasConnectionLinkExpiryPreview => !ConnectionLinkNeverExpires &&
                                                  ConnectionLinkLifetimeHours is { } hours &&
                                                  IsWholeNumber(hours, 1) && hours <= 87600;
    public TextValue ConnectionLinkExpiresAtText => HasConnectionLinkExpiryPreview
        ? TextValue.Resource("TrackedLinkExpiresAt",
            TextValue.Date(DateTimeOffset.UtcNow.AddHours((double)ConnectionLinkLifetimeHours!.Value).ToLocalTime(), "FullDateTimePattern"))
        : TextValue.Raw(string.Empty);
    public bool IsTrackedLinkRevocationVisible => PendingTrackedLinkRevocation is not null;

    public TextValue TrackedLinkRevocationDescription => TextValue.Resource("TrackedLinkRevokeDescription",
        PendingTrackedLinkRevocation?.Source.Name ?? string.Empty);

    public bool CanCreateTrackedLink => CanEdit && ShowConnectionLinkCreationForm &&
                                        ConnectionLinkName.Trim().Length is > 0 and <= 80 &&
                                        (ConnectionLinkNeverExpires || HasConnectionLinkExpiryPreview);

    public bool CanPreviousLinks => CanEdit && CanManageConnectionLinks && _page > 0;
    public bool CanNextLinks => CanEdit && CanManageConnectionLinks && (_page + 1) * 20 < _total;
    public bool ShowConnectionLinksPagination => _total > 20;

    public TextValue ConnectionLinksPageText => TextValue.Resource("AdminListPage", _page + 1,
        Math.Max(1, (_total + 19) / 20), _total);

    public bool CanConfirmTrackedLinkRevocation => CanRevokeTrackedLink(PendingTrackedLinkRevocation);

    partial void OnPendingTrackedLinkRevocationChanged(AdministrationConnectionLinkItem? oldValue,
        AdministrationConnectionLinkItem? newValue)
    {
        oldValue?.IsRevocationPending = false;
        newValue?.IsRevocationPending = true;
    }

    partial void OnSelectedConnectionLinkLifetimeChanged(AdministrationFilterOption? value)
    {
        if (_changingLifetime || value is null) return;
        _changingLifetime = true;
        try
        {
            ConnectionLinkNeverExpires = value.Id == "never";
            ConnectionLinkLifetimeHours = value.Id switch
            {
                "day" => 24,
                "week" => 168,
                "month" => 720,
                _ => ConnectionLinkLifetimeHours
            };
        }
        finally
        {
            _changingLifetime = false;
        }
    }

    partial void OnConnectionLinkLifetimeHoursChanged(decimal? value)
    {
        if (!_changingLifetime && !ConnectionLinkNeverExpires && !IsConnectionLinkCustomLifetime)
            SynchronizeLifetime(value, ConnectionLinkNeverExpires);
    }

    partial void OnConnectionLinkNeverExpiresChanged(bool value)
    {
        if (!_changingLifetime) SynchronizeLifetime(ConnectionLinkLifetimeHours, value);
    }

    public async Task InitializeAsync(string publicConnectionLink)
    {
        if (!CanManageConnectionLinks) return;
        await RunAsync(async () =>
        {
            PublicConnectionLink = publicConnectionLink;
            _page = 0;
            _visible = true;
            await LoadTrackedLinksAsync();
            IsInitialized = true;
        });
    }

    public void RefreshAccess()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanManageConnectionLinks));
        if (_writeClipboardText is not null) RefreshClipboardCommands();
        if (_retainCreationResult)
        {
            OnPropertyChanged(nameof(ShowConnectionLinkCreationForm));
            OnPropertyChanged(nameof(HasConnectionLinkDialogStatus));
            CopyCreatedConnectionLinkCommand.NotifyCanExecuteChanged();
        }
        CreateTrackedLinkCommand.NotifyCanExecuteChanged();
        RevokeTrackedLinkCommand.NotifyCanExecuteChanged();
        ConfirmTrackedLinkRevocationCommand.NotifyCanExecuteChanged();
        PreviousLinksCommand.NotifyCanExecuteChanged();
        NextLinksCommand.NotifyCanExecuteChanged();
        if (CanManageConnectionLinks) return;

        Clear();
        AccessRevoked?.Invoke(this, EventArgs.Empty);
    }

    public void SetVisible(bool value)
    {
        _visible = value;
        if (!value) CancelTrackedLinkRevocation();
        RefreshCommands();
    }

    public void Hide()
    {
        SetVisible(false);
    }

    private void ShowClipboardSuccess()
    {
        if (CanManageConnectionLinks) SetStatus(TextValue.Resource("UiLinkCopied"), false);
    }

    private void ShowClipboardFailure()
    {
        SetStatus(TextValue.Resource("UiLinkCopyFailed"), true);
    }

    internal void SetClipboardWriter(Func<string, Task<bool>>? writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) return;
        _writeClipboardText = writer;
        RefreshClipboardCommands();
    }

    internal void ClearClipboardWriter(Func<string, Task<bool>> writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) SetClipboardWriter(null);
    }

    private void RefreshClipboardCommands()
    {
        CopyPublicConnectionLinkCommand.NotifyCanExecuteChanged();
        CopyTrackedLinkCommand.NotifyCanExecuteChanged();
    }

    private bool CanCopyConnectionLinks =>
        CanManageConnectionLinks && !Token.IsCancellationRequested && _writeClipboardText is not null;

    private bool CanCopyPublicConnectionLink() => CanCopyConnectionLinks && !string.IsNullOrEmpty(PublicConnectionLink);

    [RelayCommand(CanExecute = nameof(CanCopyPublicConnectionLink), AllowConcurrentExecutions = true)]
    private Task CopyPublicConnectionLinkAsync()
    {
        if (!CanCopyPublicConnectionLink() || _writeClipboardText is not { } writer) return Task.CompletedTask;
        var link = PublicConnectionLink;
        return CopyLinkAsync(link, writer, () => PublicConnectionLink == link);
    }

    private bool CanCopyTrackedLink(AdministrationConnectionLinkItem? item) => CanCopyConnectionLinks && item is not null;

    [RelayCommand(CanExecute = nameof(CanCopyTrackedLink), AllowConcurrentExecutions = true)]
    private Task CopyTrackedLinkAsync(AdministrationConnectionLinkItem? item)
    {
        if (!CanCopyTrackedLink(item) || item is null || !ConnectionLinks.Contains(item) ||
            _writeClipboardText is not { } writer) return Task.CompletedTask;
        var link = item.Source.Link;
        return CopyLinkAsync(link, writer, () => ConnectionLinks.Contains(item) && item.Source.Link == link);
    }

    private async Task CopyLinkAsync(string link, Func<string, Task<bool>> writer, Func<bool> isCurrent)
    {
        try
        {
            if (await writer(link) && CanReportResult()) ShowClipboardSuccess();
        }
        catch (Exception)
        {
            if (CanReportResult()) ShowClipboardFailure();
        }

        return;

        bool CanReportResult() => CanCopyConnectionLinks && ReferenceEquals(_writeClipboardText, writer) && isCurrent();
    }

    private bool CanCopyCreatedConnectionLink() =>
        CanManageConnectionLinks && !Token.IsCancellationRequested &&
        HasCreatedConnectionLink && _writeCreatedLink is not null;

    [RelayCommand(CanExecute = nameof(CanCopyCreatedConnectionLink))]
    private async Task CopyCreatedConnectionLinkAsync()
    {
        if (!CanCopyCreatedConnectionLink() || CreatedConnectionLink is not { } link ||
            _writeCreatedLink is null) return;
        try
        {
            await _writeCreatedLink(link.Link);
            if (ReferenceEquals(CreatedConnectionLink, link) && CanCopyCreatedConnectionLink()) ShowClipboardSuccess();
        }
        catch (Exception)
        {
            if (ReferenceEquals(CreatedConnectionLink, link) && CanCopyCreatedConnectionLink()) ShowClipboardFailure();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreateTrackedLink))]
    private Task CreateTrackedLinkAsync()
    {
        return !CanCreateTrackedLink
            ? Task.CompletedTask
            : RunAsync(async () =>
            {
                var name = ConnectionLinkName.Trim();
                var hours = ConnectionLinkNeverExpires ? (int?)null : (int)ConnectionLinkLifetimeHours!.Value;
                if (_pendingLinkCreation is not { } pending || pending.Name != name || pending.LifetimeHours != hours)
                    _pendingLinkCreation = new CreateConnectionLinkRequest(Guid.NewGuid(), name, hours);
                var request = _pendingLinkCreation;
                var created = await _client.ExecuteAsync((api, address, token, ct) =>
                    api.CreateConnectionLinkAsync(address, token, request, ct), Token);
                if (Token.IsCancellationRequested || !CanManageConnectionLinks)
                {
                    Clear();
                    return;
                }

                ConnectionLinkName = string.Empty;
                _pendingLinkCreation = null;
                if (_retainCreationResult)
                {
                    CreatedConnectionLink = created;
                    ConnectionLinkCreated?.Invoke(this, EventArgs.Empty);
                }
                else ResetTrackedLinkForm();
                _page = 0;
                if (_visible) await LoadTrackedLinksAsync();
                else IsInitialized = false;
                _setParentStatus(TextValue.Resource("TrackedLinkReady"), false);
            });
    }

    [RelayCommand(CanExecute = nameof(CanRevokeTrackedLink))]
    private void RevokeTrackedLink(AdministrationConnectionLinkItem? item)
    {
        if (CanRevokeTrackedLink(item)) PendingTrackedLinkRevocation = item;
    }

    [RelayCommand]
    private void CancelTrackedLinkRevocation()
    {
        PendingTrackedLinkRevocation = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmTrackedLinkRevocation))]
    private Task ConfirmTrackedLinkRevocationAsync()
    {
        if (!CanConfirmTrackedLinkRevocation || PendingTrackedLinkRevocation is not { } item)
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _client.ExecuteAsync((api, address, token, ct) =>
                api.RevokeConnectionLinkAsync(address, token, item.Source.Id,
                    new RevokeConnectionLinkRequest(Guid.NewGuid()), ct), Token);
            await LoadTrackedLinksAsync();
        });
    }

    [RelayCommand(CanExecute = nameof(CanPreviousLinks))]
    private Task PreviousLinksAsync()
    {
        return !CanPreviousLinks
            ? Task.CompletedTask
            : RunAsync(async () =>
            {
                _page--;
                try
                {
                    await LoadTrackedLinksAsync();
                }
                catch
                {
                    _page++;
                    throw;
                }
            });
    }

    [RelayCommand(CanExecute = nameof(CanNextLinks))]
    private Task NextLinksAsync()
    {
        return !CanNextLinks
            ? Task.CompletedTask
            : RunAsync(async () =>
            {
                _page++;
                try
                {
                    await LoadTrackedLinksAsync();
                }
                catch
                {
                    _page--;
                    throw;
                }
            });
    }

    private CancellationToken Token { get; }

    private async Task LoadTrackedLinksAsync()
    {
        var page = await _client.ExecuteAsync(
            (api, address, token, ct) => api.GetConnectionLinksAsync(address, token, _page, ct), Token);
        if (!CanManageConnectionLinks)
        {
            Clear();
            return;
        }

        CancelTrackedLinkRevocation();
        ConnectionLinks.ReplaceWith(page.Items.Select(item => new AdministrationConnectionLinkItem(item)));
        _total = page.TotalCount;
        OnPropertyChanged(nameof(ConnectionLinksPageText));
        OnPropertyChanged(nameof(ShowConnectionLinksPagination));
        RefreshCommands();
    }

    private bool CanRevokeTrackedLink(AdministrationConnectionLinkItem? item)
    {
        return _visible && CanEdit && CanManageConnectionLinks && item is { Source.RevokedAt: null } &&
               ConnectionLinks.Contains(item);
    }

    private void SynchronizeLifetime(decimal? hours, bool neverExpires)
    {
        var id = neverExpires
            ? "never"
            : hours switch
            {
                24 => "day",
                168 => "week",
                720 => "month",
                _ => "custom"
            };
        _changingLifetime = true;
        try
        {
            SelectedConnectionLinkLifetime = LifetimeChoices.First(option => option.Id == id);
        }
        finally
        {
            _changingLifetime = false;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_disposed || IsBusy) return;
        IsBusy = true;
        SetStatus(string.Empty, false);
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_disposed || Token.IsCancellationRequested) return;
            _logger.WriteSafeFailure(exception, "tracked connection links");
            SetStatus(TextValue.Resource(exception is AppApiException { StatusCode: 409 }
                ? "AdminConflict"
                : "AdminFailed"), true);
        }
        finally
        {
            IsBusy = false;
            RefreshCommands();
        }
    }

    [RelayCommand]
    private void DismissStatus() => SetStatus(string.Empty, false);

    private void SetStatus(TextValue status, bool error)
    {
        if (!TextValue.IsEmpty(status) && TextValue.ContentEquals(Status, status))
        {
            Status = string.Empty;
            _setParentStatus(string.Empty, false);
        }
        StatusIsError = error;
        OnPropertyChanged(nameof(StatusIsError));
        Status = status;
        _setParentStatus(status, error);
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanEdit));
        CreateTrackedLinkCommand.NotifyCanExecuteChanged();
        RevokeTrackedLinkCommand.NotifyCanExecuteChanged();
        ConfirmTrackedLinkRevocationCommand.NotifyCanExecuteChanged();
        PreviousLinksCommand.NotifyCanExecuteChanged();
        NextLinksCommand.NotifyCanExecuteChanged();
    }

    private void OnClientStateChanged(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) RefreshAccess();
        });
    }

    private void Clear()
    {
        CancelTrackedLinkRevocation();
        ConnectionLinks.Clear();
        PublicConnectionLink = string.Empty;
        ResetTrackedLinkForm();
        CreatedConnectionLink = null;
        IsInitialized = false;
        _page = _total = 0;
        OnPropertyChanged(nameof(ConnectionLinksPageText));
        OnPropertyChanged(nameof(ShowConnectionLinksPagination));
    }

    private static bool IsWholeNumber(decimal? value, int minimum)
    {
        return value is { } number && number >= minimum && decimal.Truncate(number) == number;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetClipboardWriter(null);
        _client.StateChanged -= OnClientStateChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        Clear();
    }
}
