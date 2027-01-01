using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Http;
using Rokat.Desktop.Localization;
using Rokat.Desktop.SingleInstance;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Checks a server address or connection link and owns the add-server preview lifetime.</summary>
public sealed partial class AddServerViewModel(
    ServerDiagnostics diagnostics, ConnectionLinkActivation activation,
    Func<Uri, bool> isServerAlreadySaved,
    Func<ConnectionLink, ServerInfoResponse, Task<bool>> saveServer,
    Func<ConnectionLink, ServerInfoResponse, Task> connectServer,
    Action closeForm, Func<Task<string?>>? clipboardTextProvider, Func<string, Task>? clipboardTextWriter,
    ILogger logger, CancellationToken lifetimeToken, Func<Uri?, Task> presentDiagnosticExport)
    : ObservableObject, IDisposable
{
    private Func<Task<string?>>? _clipboardTextProvider = clipboardTextProvider;
    private Func<string, Task>? _clipboardTextWriter = clipboardTextWriter;
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
    private CancellationTokenSource? _checkCancellation;
    private long _checkRevision;
    private ConnectionLink? _checkedLink;
    private PublicPreview? _publicPreview;
    private bool _disposed;

    /// <summary>Restricts an address change to the selected server's existing identity.</summary>
    public (Guid InstanceId, string IdentityKey)? ExpectedServer { get; init; }
    public bool IsChangingAddress => ExpectedServer is not null;
    internal Func<ServerTrustChange, CancellationToken, Task<ServerTrustReviewOutcome>>? ReviewServerTrustChange { get; init; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAddServerCommand))]
    public partial string Link { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveLabel))]
    [NotifyCanExecuteChangedFor(nameof(RejectCommand), nameof(SaveCommand), nameof(CheckAddServerCommand),
        nameof(ImportClipboardCommand))]
    public partial bool IsSaving { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckedServer), nameof(ShowCheckAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckAddServerCommand), nameof(SaveCommand))]
    private partial ServerInfoResponse? CheckedServer { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCheckAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckAddServerCommand), nameof(CancelCheckCommand), nameof(SaveCommand))]
    public partial bool IsChecking { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCheckAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckAddServerCommand))]
    public partial bool IsServerSaved { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddressFeedback))]
    public partial TextValue Status { get; private set; } = string.Empty;

    // Clipboard/save failures are operation notifications, not validation of the address.
    public bool HasAddressFeedback => !TextValue.IsEmpty(Status) && Status.ResourceKey is not
        ("UiUnableToReadTheClipboard" or "UiUnableToSaveTheServerTryAgain");

    [RelayCommand]
    private void DismissStatus() => Status = string.Empty;

    [ObservableProperty] public partial Servers.ServerDetailsViewModel? Preview { get; private set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckLabel))]
    public partial bool HasConnectionError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveLabel))]
    private partial bool HasSaveError { get; set; }

    [RelayCommand]
    private Task OpenDiagnosticExportAsync() => !_disposed && !IsSuspended
        ? presentDiagnosticExport(ParseTarget(Link)?.ServerAddress)
        : Task.CompletedTask;

    public bool HasCheckedServer => CheckedServer is not null;
    public bool ShowCheckAction => !HasCheckedServer && !IsChecking && !IsServerSaved;
    internal bool IsSuspended => _lifetime.IsCancellationRequested;

    public TextValue CheckLabel => TextValue.Resource(HasConnectionError ? "UiRetry" : "AddServerCheck");
    public TextValue SaveLabel => TextValue.Resource(IsSaving ? "AddServerSaving" :
        HasSaveError ? "UiRetry" : IsChangingAddress ? "Connect" : "AddServerAndConnect");

    private bool CanCheck() => !_disposed && !IsSuspended && ShowCheckAction && !IsSaving &&
                               !string.IsNullOrWhiteSpace(Link);

    private bool CanSave() => !_disposed && !IsSuspended && HasCheckedServer && !IsChecking && !IsSaving &&
                              _checkedLink is not null;

    private bool CanReject() => !_disposed && !IsSuspended && !IsSaving;
    private bool CanCancelCheck() => !_disposed && !IsSuspended && IsChecking;
    private bool CanImportClipboard() => !_disposed && !IsSuspended && !IsSaving &&
                                         _clipboardTextProvider is not null;

    public void SetClipboardTextWriter(Func<string, Task>? writer)
    {
        _clipboardTextWriter = writer;
        Preview?.SetClipboardTextWriter(writer);
    }

    public void SetClipboardTextProvider(Func<Task<string?>>? provider)
    {
        _clipboardTextProvider = provider;
        ImportClipboardCommand.NotifyCanExecuteChanged();
    }

    partial void OnLinkChanged(string value)
    {
        if (_publicPreview is { } preview && ParseTarget(value)?.ServerAddress != preview.Address)
            _publicPreview = null;
        InvalidateCheck();
        IsServerSaved = false;
        HasConnectionError = false;
        HasSaveError = false;
        SetStatus(null);
    }

    /// <summary>Keeps the selected listing and its public-only connection policy through preview and save.</summary>
    internal async Task PreviewDiscoveredAsync(Uri address, Guid? expectedInstance,
        Func<Uri, CancellationToken, Task<ServerInfoResponse>>? readPublic = null, string? expectedKey = null)
    {
        if (_disposed || IsSuspended) return;
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address) || !ServerAddressPolicy.IsValidHttpOrigin(address))
        {
            InvalidateCheck();
            SetStatus("DiscoveryCandidateUnavailable", isError: true);
            return;
        }
        Link = address.GetLeftPart(UriPartial.Authority);
        _publicPreview = new PublicPreview(ServerContext.NormalizeAddress(address), expectedInstance,
            readPublic ?? ReadPublicAsync, expectedKey);
        if (CanCheck()) await CheckAddServerCommand.ExecuteAsync(null);
    }

    private static async Task<ServerInfoResponse> ReadPublicAsync(Uri address, CancellationToken token)
    {
        using var http = new HttpClient(ServerHttpTransport.CreatePublicServerHandler(address));
        http.Timeout = TimeSpan.FromSeconds(10);
        http.MaxResponseContentBufferSize = 1024 * 1024;
        return await new HttpAppApi(http).GetServerInfoAsync(address, token).ConfigureAwait(false);
    }

    private sealed record PublicPreview(Uri Address, Guid? ExpectedInstance,
        Func<Uri, CancellationToken, Task<ServerInfoResponse>> Read, string? ExpectedKey)
    {
        public async Task<ServerInfoResponse> VerifyAsync(Uri address, CancellationToken token)
        {
            if (address != Address) throw new AppApiException(AppApiError.InvalidAddress);
            var info = await Read(address, token).ConfigureAwait(false);
            if (info.InstanceId == Guid.Empty || info.PasswordRequired || info.SetupRequired ||
                ExpectedKey is not null && info.IdentityKey != ExpectedKey ||
                ExpectedInstance is { } expected && (info.InstanceId != expected ||
                    info.Network is not { Enabled: true, Recommendations: true, Discoverable: true }))
                throw new AppApiException(AppApiError.InvalidResponse);
            return info;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheck), AllowConcurrentExecutions = true)]
    private async Task CheckAddServerAsync()
    {
        if (!CanCheck()) return;
        InvalidateCheck();
        SetStatus(null);
        HasConnectionError = false;
        var link = ParseTarget(Link);
        if (link is null)
        {
            SetStatus("UiInvalidServerAddress", isError: true);
            return;
        }

        if (isServerAlreadySaved(link.ServerAddress))
        {
            SetStatus("UiThisServerIsAlreadyInTheList");
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _checkCancellation = cancellation;
        IsChecking = true;
        SetStatus("ServerState_Checking");
        try
        {
            ClientOperationalDiagnostics.SetLastServerOrigin(link.ServerAddress);
            var discovered = _publicPreview;
            var info = discovered is null
                ? await diagnostics.CheckAsync(link.ServerAddress.AbsoluteUri, cancellation.Token)
                : await discovered.VerifyAsync(link.ServerAddress, cancellation.Token);
            if (!IsCurrentCheck(cancellation)) return;
            if (info.InstanceId == Guid.Empty) throw new AppApiException(AppApiError.InvalidResponse);
            if (ExpectedServer is { } expected &&
                (expected.InstanceId != info.InstanceId || expected.IdentityKey != info.IdentityKey))
                throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
            if (info.ProtocolVersion != ProtocolConstants.ApiVersion)
                throw new AppApiException(AppApiError.IncompatibleServer);
            if (isServerAlreadySaved(link.ServerAddress))
            {
                SetStatus("UiThisServerIsAlreadyInTheList");
                return;
            }

            var preview = new Servers.ServerDetailsViewModel((address, token) => discovered is null
                ? diagnostics.CheckAsync(address.AbsoluteUri, token)
                : discovered.VerifyAsync(address, token));
            if (_clipboardTextWriter is not null) preview.SetClipboardTextWriter(_clipboardTextWriter);
            preview.SetMonitoring(true);
            Preview = preview;
            _checkedLink = link;
            CheckedServer = info;
            SetStatus(null);
            _ = preview.LoadAsync(link.ServerAddress, info);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (AppApiException exception)
        {
            if (!IsCurrentCheck(cancellation)) return;
            var key = _publicPreview is not null ? "DiscoveryCandidateUnavailable" : AppApiErrorText.Key(exception);
            if (_publicPreview is null && ExpectedServer is null && link.ReferenceCode is null &&
                exception.TrustChange is { } observed &&
                ServerContext.NormalizeAddress(link.ServerAddress) == observed.Previous.Address &&
                ReviewServerTrustChange is { } review)
            {
                var outcome = await review(observed, cancellation.Token).ConfigureAwait(true);
                if (!IsCurrentCheck(cancellation)) return;
                if (outcome is ServerTrustReviewOutcome.Replaced or ServerTrustReviewOutcome.Declined)
                {
                    // Keep this active form alive. A confirmed replacement returns it to the
                    // same ordinary Check state, with the precise origin (not an invitation).
                    HasConnectionError = false;
                    SetStatus(null);
                    if (outcome == ServerTrustReviewOutcome.Replaced)
                        Link = observed.Candidate.Address.AbsoluteUri;
                    return;
                }
                if (outcome == ServerTrustReviewOutcome.Failed) key = "ConnectionError_ServerTrustChangeFailed";
            }
            if (IsCurrentCheck(cancellation))
            {
                HasConnectionError = true;
                IsStatusError = true;
                Status = TextValue.Resource(key);
            }
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "AddServerCheck");
            if (!IsCurrentCheck(cancellation)) return;
            HasConnectionError = true;
            SetStatus("UiUnableToCheckTheServerTryAgain", isError: true);
        }
        finally
        {
            if (ReferenceEquals(_checkCancellation, cancellation))
            {
                _checkCancellation = null;
                IsChecking = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelCheck))]
    private void CancelCheck()
    {
        if (!CanCancelCheck()) return;
        InvalidateCheck();
        SetStatus(null);
    }

    [RelayCommand(CanExecute = nameof(CanImportClipboard))]
    private async Task ImportClipboardAsync()
    {
        if (!CanImportClipboard() || _clipboardTextProvider is not { } read) return;
        SetStatus(null);
        var revision = _checkRevision;
        try
        {
            var text = await read().ConfigureAwait(true);
            if (revision == _checkRevision && CanImportClipboard() && !string.IsNullOrWhiteSpace(text))
                Link = text;
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "AddServerClipboard");
            if (revision == _checkRevision && CanImportClipboard() && !IsChecking && !IsServerSaved)
                SetStatus("UiUnableToReadTheClipboard", isError: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanReject))]
    private void Reject()
    {
        Link = string.Empty;
        InvalidateCheck();
        closeForm();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave() || _checkedLink is not { } link || CheckedServer is not { } info) return;
        if (isServerAlreadySaved(link.ServerAddress))
        {
            InvalidateCheck();
            SetStatus("UiThisServerIsAlreadyInTheList");
            return;
        }

        IsSaving = true;
        HasSaveError = false;
        SetStatus(null);
        var reviewed = info;
        try
        {
            if (_publicPreview is { } discovered)
            {
                var current = await discovered.VerifyAsync(link.ServerAddress, _lifetime.Token);
                if (IsSuspended || !ReferenceEquals(_publicPreview, discovered) || !ReferenceEquals(_checkedLink, link))
                    return;
                if (current.InstanceId != info.InstanceId || current.IdentityKey != info.IdentityKey)
                    throw new AppApiException(AppApiError.InvalidResponse);
                info = current;
            }
            var added = await saveServer(link, info).ConfigureAwait(true);
            if (IsSuspended || !ReferenceEquals(_checkedLink, link)) return;
            IsServerSaved = added;
            InvalidateCheck();
            if (!added) SetStatus("UiThisServerIsAlreadyInTheList");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (AppApiException) when (_publicPreview is not null)
        {
            InvalidateCheck();
            HasConnectionError = true;
            SetStatus("DiscoveryCandidateUnavailable", isError: true);
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "AddServerSave");
            if (!IsSuspended)
            {
                HasSaveError = true;
                SetStatus("UiUnableToSaveTheServerTryAgain", isError: true);
            }
        }
        finally
        {
            IsSaving = false;
        }

        if (IsServerSaved && !IsSuspended)
            await connectServer(link, reviewed).ConfigureAwait(true);
    }

    private ConnectionLink? ParseTarget(string text)
    {
        if (activation.TryParse(text, out var link)) return link;
        return ClientApplicationAddressPolicy.TryParseOrigin(text, out var address)
            ? new ConnectionLink(ServerContext.NormalizeAddress(address), null)
            : null;
    }

    private bool IsCurrentCheck(CancellationTokenSource cancellation) =>
        ReferenceEquals(_checkCancellation, cancellation) && !cancellation.IsCancellationRequested;

    private void SetStatus(string? resourceKey, bool isError = false)
    {
        IsStatusError = isError;
        Status = resourceKey is null ? string.Empty : TextValue.Resource(resourceKey);
    }

    private void InvalidateCheck()
    {
        _checkRevision++;
        var cancelledCheck = _checkCancellation;
        _checkCancellation = null;
        IsChecking = false;
        cancelledCheck?.Cancel();
        _checkedLink = null;
        CheckedServer = null;
        Preview?.Dispose();
        Preview = null;
        SaveCommand.NotifyCanExecuteChanged();
    }

    internal void Suspend()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        Preview?.SetMonitoring(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        InvalidateCheck();
        _clipboardTextProvider = null;
        _clipboardTextWriter = null;
        _lifetime.Dispose();
    }
}
