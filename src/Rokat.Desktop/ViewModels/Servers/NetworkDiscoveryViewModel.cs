using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Transport.Network;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Owns Network search, visibility and its results.</summary>
public sealed partial class NetworkDiscoveryViewModel : ObservableObject, IDisposable
{
    private readonly Func<Uri, Guid?, Task> _openServer;
    private readonly Func<Uri, Guid, string, Task>? _openVerifiedServer;
    private readonly Action? _openingStarted;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private CancellationTokenSource? _openRequest;

    public NetworkDiscoveryViewModel(NetworkDiscoveryService network, IPublicNetworkCardClient cards,
        Func<CancellationToken, Task<IReadOnlyList<NetworkDiscoverySource>>> sources,
        Func<ReadOnlyMemory<byte>> seed, Func<Uri, Guid?, Task> openServer, Action? openingStarted = null,
        Func<Uri, Guid, string, Task>? openVerifiedServer = null)
    {
        _networkRows = new DiscoveryNetworkRows(RefreshNetworkState);
        _network = network;
        _cards = cards;
        _sources = sources;
        _seed = seed;
        _openServer = openServer;
        _openVerifiedServer = openVerifiedServer;
        _openingStarted = openingStarted;
    }
    private readonly NetworkDiscoveryService _network;
    private readonly HashSet<Guid> _ineligible = [];
    private readonly DiscoveryNetworkRows _networkRows;
    private readonly IPublicNetworkCardClient _cards;
    private readonly Func<CancellationToken, Task<IReadOnlyList<NetworkDiscoverySource>>> _sources;
    private readonly Func<ReadOnlyMemory<byte>> _seed;
    private CancellationTokenSource? _networkLoad;
    [ObservableProperty] public partial bool IsNetworkBusy { get; private set; }
    [ObservableProperty] public partial bool HasLoadedNetwork { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NetworkError))] public partial string? NetworkErrorKey { get; private set; }
    [ObservableProperty] public partial bool HasNetworkSources { get; private set; }
    public ObservableCollection<DiscoveryNetworkCandidate> NetworkResults => _networkRows.NetworkResults;
    public bool HasNetworkResults => NetworkResults.Count > 0;
    public TextValue NetworkSearchSummary => HasNetworkResults
        ? TextValue.Resource(IsNetworkBusy ? "DiscoveryNetworkSearching" : "DiscoveryFoundCount", NetworkResults.Count)
        : TextValue.Resource(IsNetworkBusy ? "DiscoveryLoading" : "DiscoveryRecommendations");
    public bool CanStartNetworkSearch => !IsNetworkBusy && !HasLoadedNetwork;
    public TextValue NetworkError => NetworkErrorKey is { } key ? TextValue.Resource(key) : string.Empty;
    public bool HasNetworkError => NetworkErrorKey is not null;
    private bool IsNetworkEmpty => !IsNetworkBusy && HasLoadedNetwork && !HasNetworkResults && !HasNetworkError;
    public bool ShowNetworkEmpty => IsNetworkEmpty && HasNetworkSources;
    public bool ShowNoNetworkSources => IsNetworkEmpty && !HasNetworkSources;
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(NetworkErrorKey):
                OnPropertyChanged(nameof(HasNetworkError));
                RefreshNetworkState();
                break;
            case nameof(IsNetworkBusy):
                OnPropertyChanged(nameof(CanStartNetworkSearch));
                RefreshNetworkState();
                break;
        }

        base.OnPropertyChanged(e);
    }

    [RelayCommand]
    private async Task SearchNetworkAsync(CancellationToken cancellationToken)
    {
        if (_disposed || IsNetworkBusy) return;
        CancelLoad(ref _networkLoad);
        _networkLoad = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = _networkLoad.Token;
        IsNetworkBusy = true;
        NetworkErrorKey = null;
        // A new search revalidates every public card. Only changes received during or after
        // this request may invalidate a response that was still in flight.
        _ineligible.Clear();
        try
        {
            var sources = await _sources(token);
            if (_disposed || token.IsCancellationRequested) return;
            HasNetworkSources = sources.Count > 0;
            ClearNetworkResults();
            if (sources.Count == 0)
            {
                HasLoadedNetwork = true;
                return;
            }
            var result = await _network.SearchAsync(sources, _seed(), async item =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || token.IsCancellationRequested || _ineligible.Contains(item.InstanceId)) return;
                    _networkRows.ShowVerifiedCard(item);
                }, Avalonia.Threading.DispatcherPriority.Background, token);
            }, token);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || token.IsCancellationRequested) return;
                var failedCards = result.Candidates.Any(item => item.Error is not null && !_ineligible.Contains(item.InstanceId));
                var activeSources = sources.Count - result.InactiveSourceCount;
                HasNetworkSources = activeSources > 0;
                NetworkErrorKey = (failedCards, HasNetworkResults, result.Failures.Count) switch
                {
                    (true, true, _) => "DiscoveryNetworkCardsPartial",
                    (true, false, _) => "DiscoveryNetworkCardsUnavailable",
                    (_, _, 0) => null,
                    (_, true, _) => "DiscoveryNetworkResultsPartial",
                    (_, false, var count) when count == activeSources => "DiscoveryNetworkUnavailable",
                    _ => "DiscoveryNetworkPartial"
                };
                HasLoadedNetwork = true;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_disposed || token.IsCancellationRequested) return;
            NetworkErrorKey = "DiscoveryNetworkUnavailable";
            HasLoadedNetwork = true;
        }
        finally { IsNetworkBusy = false; }
    }

    /// <summary>Invalidates an open search from an existing session without polling the public card.</summary>
    internal void UpdateVisibility(Guid instanceId, bool visible)
    {
        if (_disposed) return;
        if (visible)
        {
            _ineligible.Remove(instanceId);
            return;
        }
        _ineligible.Add(instanceId);
        _networkRows.Remove(instanceId);
        if (!HasNetworkResults && NetworkErrorKey == "DiscoveryNetworkResultsPartial")
            NetworkErrorKey = "DiscoveryNetworkPartial";
        if (!HasNetworkResults && NetworkErrorKey == "DiscoveryNetworkCardsPartial")
            NetworkErrorKey = "DiscoveryNetworkCardsUnavailable";
        RefreshNetworkState();
    }

    [RelayCommand]
    private async Task OpenNetworkCandidateAsync(DiscoveryNetworkCandidate? row)
    {
        var candidate = row?.Candidate;
        if (candidate?.Card is null || IsBusy || _disposed || _ineligible.Contains(candidate.InstanceId)) return;
        if (NetworkErrorKey == "DiscoveryCandidateUnavailable") NetworkErrorKey = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _openRequest = lifetime;
        IsBusy = true;
        _openingStarted?.Invoke();
        try
        {
            var currentCard = await _cards.ReadAsync(candidate.Address, candidate.InstanceId, lifetime.Token);
            if (!string.IsNullOrWhiteSpace(currentCard.IdentityKey) &&
                currentCard.IdentityKey == candidate.Card.IdentityKey)
            {
                if (_disposed || lifetime.IsCancellationRequested || _ineligible.Contains(candidate.InstanceId)) return;
                if (_openVerifiedServer is { } open && currentCard.IdentityKey is { } key)
                    await open(new Uri(candidate.Address), candidate.InstanceId, key);
                else
                    await _openServer(new Uri(candidate.Address), candidate.InstanceId);
            }
            else
            {
                if (!_networkRows.TryGetValue(candidate.InstanceId, out var current) || !ReferenceEquals(current, row)) return;
                UpdateVisibility(candidate.InstanceId, false);
                NetworkErrorKey = "DiscoveryCandidateUnavailable";
                RefreshNetworkState();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (NetworkCardIneligibleException)
        {
            if (!_disposed && !lifetime.IsCancellationRequested)
            {
                UpdateVisibility(candidate.InstanceId, false);
                NetworkErrorKey = "DiscoveryCandidateUnavailable";
                RefreshNetworkState();
            }
        }
        catch (Exception) { if (!_disposed && !lifetime.IsCancellationRequested) NetworkErrorKey = "DiscoveryCandidateUnavailable"; }
        finally
        {
            if (ReferenceEquals(_openRequest, lifetime)) _openRequest = null;
            IsBusy = false;
        }
    }

    internal void CancelOpening() => _openRequest?.Cancel();

    private void ClearNetworkResults()
    {
        _networkRows.Clear();
        RefreshNetworkState();
    }

    private void RefreshNetworkState()
    {
        OnPropertyChanged(nameof(NetworkSearchSummary));
        OnPropertyChanged(nameof(HasNetworkResults));
        OnPropertyChanged(nameof(ShowNetworkEmpty));
        OnPropertyChanged(nameof(ShowNoNetworkSources));
    }

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    private static void CancelLoad(ref CancellationTokenSource? load)
    {
        load?.Cancel();
        load?.Dispose();
        load = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        CancelLoad(ref _networkLoad);
        _lifetime.Dispose();
    }
}
