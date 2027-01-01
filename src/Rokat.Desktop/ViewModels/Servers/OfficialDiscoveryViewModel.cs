using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Transport.Network;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Owns official catalog search, filters and reports.</summary>
public sealed partial class OfficialDiscoveryViewModel : ObservableObject, IDisposable
{
    private readonly Func<Uri, Guid?, Task> _openServer;
    private readonly Action? _openingStarted;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private CancellationTokenSource? _openRequest;

    public OfficialDiscoveryViewModel(OfficialCatalogClient catalog, Func<Uri, Guid?, Task> openServer,
        Func<ServerCatalogQuery, CancellationToken, Task<ServerCatalogPage>>? readCatalog, Action? openingStarted = null)
    {
        _catalog = catalog;
        _readCatalog = readCatalog ?? catalog.ReadServersAsync;
        _openServer = openServer;
        _openingStarted = openingStarted;
        SelectedSort = SortOptions[0];
        Strings.CultureMessenger.Register<OfficialDiscoveryViewModel, Strings.CultureChangedMessage>(this,
            static (model, _) =>
            {
                if (!string.IsNullOrWhiteSpace(model.SearchText)) model.FiltersChanged();
            });
    }
    private readonly OfficialCatalogClient _catalog;
    private readonly Func<ServerCatalogQuery, CancellationToken, Task<ServerCatalogPage>> _readCatalog;
    private bool _changingFilters;
    private ListingReport? _pendingReport;
    public BatchObservableCollection<DiscoveryListingCard> CatalogResults { get; } = [];
    public BatchObservableCollection<DiscoveryFilterOption> CategoryOptions { get; } = [];
    public BatchObservableCollection<DiscoveryFilterOption> TagOptions { get; } = [];
    public BatchObservableCollection<DiscoveryFilterOption> LanguageOptions { get; } = [];
    public IReadOnlyList<DiscoveryFilterOption> SortOptions { get; } =
        [new("Popular", "DiscoverySortPopular"), new("Newest", "DiscoverySortNewest")];
    public IReadOnlyList<DiscoveryFilterOption> ReportReasons { get; } =
    [
        new("spam", "DiscoveryReportSpam"), new("fraud", "DiscoveryReportFraud"),
        new("malware", "DiscoveryReportMalware"), new("prohibited", "DiscoveryReportProhibited"),
        new("offensive", "DiscoveryReportOffensive"), new("misleading", "DiscoveryReportMisleading"),
        new("incorrect", "DiscoveryReportIncorrect"), new("unavailable", "ConnectionError_Unreachable"),
        new("other", "DiscoveryCategory_other")
    ];

    [ObservableProperty] public partial string SearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial DiscoveryFilterOption? SelectedLanguage { get; set; }
    public string LanguageFilter => SelectedLanguage?.Id ?? string.Empty;
    [ObservableProperty] public partial DiscoveryFilterOption? SelectedSort { get; set; }
    [ObservableProperty] public partial bool ActiveOnly { get; set; }
    [ObservableProperty] public partial bool IsCatalogBusy { get; private set; }
    [ObservableProperty] public partial bool HasLoadedCatalog { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CatalogError))] public partial string? CatalogErrorKey { get; private set; }
    [ObservableProperty] public partial DiscoveryListingCard? SelectedReportCard { get; set; }
    [ObservableProperty] public partial DiscoveryFilterOption? SelectedReportReason { get; set; }
    [ObservableProperty] public partial string ReportComment { get; set; } = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReportStatus))] public partial string? ReportStatusKey { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReportError))] public partial string? ReportErrorKey { get; private set; }

    public TextValue CatalogError => CatalogErrorKey is { } key ? TextValue.Resource(key) : string.Empty;
    public TextValue ReportStatus => ReportStatusKey is { } key ? TextValue.Resource(key) : string.Empty;
    public TextValue ReportError => ReportErrorKey is { } key ? TextValue.Resource(key) : string.Empty;
    public bool CanSubmitReport => SelectedReportCard is not null && SelectedReportReason is not null &&
                                   ReportComment.Length <= 1000 && !IsBusy;
    public bool HasCatalogResults => CatalogResults.Count > 0;
    public bool HasAdvancedFilters => ActiveOnly || LanguageFilter.Length > 0 ||
                                      CategoryOptions.Any(option => option.IsSelected) || TagOptions.Any(option => option.IsSelected);
    public bool HasActiveFilters => HasAdvancedFilters || !string.IsNullOrWhiteSpace(SearchText);
    public bool HasReport => SelectedReportCard is not null;
    public bool HasCatalogError => CatalogErrorKey is not null;
    public bool HasReportStatus => ReportStatusKey is not null;
    public bool HasReportError => ReportErrorKey is not null;
    public bool ShowCatalogEmpty => !IsCatalogBusy && HasLoadedCatalog && !HasCatalogError && !HasCatalogResults;
    public bool ShowCatalogFeedback => !IsCatalogBusy && !HasCatalogResults;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SearchText) or nameof(SelectedLanguage) or nameof(ActiveOnly) or nameof(SelectedSort):
                FiltersChanged();
                break;
            case nameof(SelectedReportCard):
                OnPropertyChanged(nameof(HasReport));
                break;
            case nameof(SelectedReportReason) or nameof(ReportComment):
                OnPropertyChanged(nameof(CanSubmitReport));
                break;
            case nameof(CatalogErrorKey):
                OnPropertyChanged(nameof(HasCatalogError));
                OnPropertyChanged(nameof(ShowCatalogEmpty));
                break;
            case nameof(ReportStatusKey):
                OnPropertyChanged(nameof(HasReportStatus));
                break;
            case nameof(ReportErrorKey):
                OnPropertyChanged(nameof(HasReportError));
                break;
            case nameof(IsCatalogBusy):
                OnPropertyChanged(nameof(ShowCatalogEmpty));
                OnPropertyChanged(nameof(ShowQueryLoading));
                OnPropertyChanged(nameof(ShowCatalogFeedback));
                break;
        }

        base.OnPropertyChanged(e);
    }

    [RelayCommand]
    private void ResetFilters()
    {
        _changingFilters = true;
        try
        {
            SearchText = string.Empty;
            SelectedLanguage = LanguageOptions.FirstOrDefault();
            ActiveOnly = false;
            SelectedSort = SortOptions[0];
            foreach (var option in CategoryOptions.Concat(TagOptions)) option.IsSelected = false;
        }
        finally { _changingFilters = false; }
        FiltersChanged();
    }

    [RelayCommand]
    private void SelectReport(DiscoveryListingCard? card)
    {
        SelectedReportCard = card;
        SelectedReportReason = null;
        ReportComment = string.Empty;
        _pendingReport = null;
        ReportStatusKey = ReportErrorKey = null;
    }

    [RelayCommand]
    private void CancelReport()
    {
        SelectedReportCard = null;
        _pendingReport = null;
        ReportStatusKey = ReportErrorKey = null;
    }

    [RelayCommand]
    private async Task OpenCatalogServerAsync(DiscoveryListingCard? card)
    {
        if (card is null || IsBusy || _disposed || !OfficialCatalogClient.TryServerAction(card.Listing.ActionUrl, out var address)) return;
        CatalogErrorKey = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _openRequest = lifetime;
        IsBusy = true;
        _openingStarted?.Invoke();
        try
        {
            if (await ServerAddressPolicy.IsSupportedHostAsync(address, lifetime.Token))
            {
                if (_disposed || lifetime.IsCancellationRequested) return;
                await _openServer(address, null);
            }
            else if (!_disposed) CatalogErrorKey = "DiscoveryCandidateUnavailable";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { if (!_disposed && !lifetime.IsCancellationRequested) CatalogErrorKey = "DiscoveryCandidateUnavailable"; }
        finally
        {
            if (ReferenceEquals(_openRequest, lifetime)) _openRequest = null;
            IsBusy = false;
        }
    }

    internal void CancelOpening() => _openRequest?.Cancel();

    [RelayCommand]
    private async Task SubmitReportAsync(CancellationToken cancellationToken)
    {
        if (!CanSubmitReport || SelectedReportCard is null || SelectedReportReason is null || _disposed) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        IsBusy = true;
        ReportErrorKey = null;
        var comment = string.IsNullOrWhiteSpace(ReportComment) ? null : ReportComment.Trim();
        var report = _pendingReport is { } pending && pending.ExpectedRevision == SelectedReportCard.Listing.Revision &&
                     pending.Reason == SelectedReportReason.Id && pending.Comment == comment
            ? pending
            : new ListingReport(Guid.NewGuid(), SelectedReportCard.Listing.Revision, SelectedReportReason.Id, comment);
        _pendingReport = report;
        try
        {
            await _catalog.ReportAsync(SelectedReportCard.Listing, report, linked.Token);
            ReportStatusKey = "DiscoveryReportSent";
            _pendingReport = null;
            SelectedReportCard = null;
            ReportComment = string.Empty;
            SelectedReportReason = null;
        }
        catch (HttpRequestException) { ReportErrorKey = "DiscoveryReportFailed"; }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception) { ReportErrorKey = "DiscoveryReportFailed"; }
        finally { IsBusy = false; OnPropertyChanged(nameof(CanSubmitReport)); }
    }

    private void FiltersChanged()
    {
        if (_changingFilters || _disposed) return;
        OnPropertyChanged(nameof(HasAdvancedFilters));
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!HasLoadedCatalog) return;
        // Keep the search tools mounted but never present a previous query's results as matches.
        SetContinuation(null);
        CatalogResults.Clear();
        OnPropertyChanged(nameof(HasCatalogResults));
        SearchCatalogCommand.Execute(null);
    }

    [ObservableProperty] public partial bool IsBusy { get; private set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        _lifetime.Cancel();
        _catalog.Dispose();
        _lifetime.Dispose();
    }
}
