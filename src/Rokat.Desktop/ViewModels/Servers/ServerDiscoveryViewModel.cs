using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Transport.Network;
using Rokat.Contracts.Catalog;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Coordinates the two independent discovery tabs.</summary>
public sealed partial class ServerDiscoveryViewModel : ObservableObject, IDisposable
{
    public NetworkDiscoveryViewModel Network { get; }
    public OfficialDiscoveryViewModel Catalog { get; }
    internal DiscoveryIconLoader Icons { get; }
    [ObservableProperty] public partial int SelectedTabIndex { get; set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectedTabIndex)) OnPropertyChanged(nameof(IsSearching));
        base.OnPropertyChanged(e);
    }

    public bool IsSearching => SelectedTabIndex == 0
        ? Network.IsNetworkBusy || Network.IsBusy
        : Catalog.IsCatalogBusy || Catalog.IsBusy;
    private void OnNetworkOpening() => Catalog.CancelOpening();
    private void OnCatalogOpening() => Network.CancelOpening();
    private void OnChildChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(NetworkDiscoveryViewModel.IsBusy) or nameof(NetworkDiscoveryViewModel.IsNetworkBusy)
            or nameof(OfficialDiscoveryViewModel.IsCatalogBusy))) return;

        OnPropertyChanged(nameof(IsSearching));
    }

    public ServerDiscoveryViewModel(NetworkDiscoveryService network, IPublicNetworkCardClient cards,
        OfficialCatalogClient catalog,
        Func<CancellationToken, Task<IReadOnlyList<NetworkDiscoverySource>>> sources,
        Func<ReadOnlyMemory<byte>> seed, Func<Uri, Guid?, Task> openServer,
        Func<ServerCatalogQuery, CancellationToken, Task<ServerCatalogPage>>? readCatalog = null,
        Func<PublicListing, CancellationToken, Task<byte[]?>>? readIcon = null,
        Func<Uri, Guid, string, Task>? openVerifiedServer = null)
    {
        Icons = new DiscoveryIconLoader(readIcon ?? catalog.ReadIconAsync);
        Network = new NetworkDiscoveryViewModel(network, cards, sources, seed, openServer, OnNetworkOpening, openVerifiedServer);
        Catalog = new OfficialDiscoveryViewModel(catalog, openServer, readCatalog, OnCatalogOpening);
        Network.PropertyChanged += OnChildChanged;
        Catalog.PropertyChanged += OnChildChanged;
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 0) Catalog.CancelOpening();
        else Network.CancelOpening();
    }

    /// <summary>Starts only the displayed source. Returning to a failed tab leaves retry to the user.</summary>
    internal void LoadTab(int index)
    {
        if (index == 0 && Network.CanStartNetworkSearch)
            Network.SearchNetworkCommand.Execute(null);
        else if (index == 1 && !Catalog.HasLoadedCatalog && !Catalog.IsCatalogBusy && !Catalog.HasCatalogError)
            Catalog.SearchCatalogCommand.Execute(null);
    }

    public void Dispose()
    {
        Network.PropertyChanged -= OnChildChanged;
        Catalog.PropertyChanged -= OnChildChanged;
        Icons.Dispose();
        Network.Dispose();
        Catalog.Dispose();
    }
}

/// <summary>Localized public listing with metrics.</summary>
public sealed class DiscoveryListingCard(PublicListing listing)
{
    public PublicListing Listing { get; } = listing;
    private TextValue OnlineCount => Listing.OnlineCount is { } online ? TextValue.Number(online, "N0") : TextValue.Raw("—");
    private TextValue MemberCount => Listing.MemberCount is { } members ? TextValue.Number(members, "N0") : TextValue.Raw("—");
    public TextValue OnlineText => TextValue.Resource("DiscoveryListingOnline", OnlineCount);
    public TextValue MembersText => TextValue.Resource("UiParticipantCount", MemberCount);
    public TextValue UpdatedText => TextValue.Resource("UiUpdatedAt", TextValue.Number(Listing.LastSeenAt.ToLocalTime(), "g"));
    public TextValue Topics => TextValue.Join(" · ", Listing.Categories.Select(id => TextValue.Resource("DiscoveryCategory_" + id))
        .Concat(Listing.Tags.Select(tag => TextValue.Raw(tag))));
    public string Initials => string.Concat(Listing.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => System.Globalization.StringInfo.GetNextTextElement(word).ToUpperInvariant()));
    public TextValue Metrics => TextValue.Resource("DiscoveryListingMetrics", MemberCount, OnlineCount,
        TextValue.Raw("{0:g}", Listing.LastSeenAt.ToLocalTime()));
}

/// <summary>Displays a recommendation without exposing the servers that contributed it.</summary>
public sealed class DiscoveryNetworkCandidate(NetworkCandidate candidate) : ObservableObject
{
    public NetworkCandidate Candidate { get; private set; } = candidate;
    internal void UpdateVotes(NetworkCandidate item)
    {
        Candidate = item;
        OnPropertyChanged(nameof(Candidate));
        OnPropertyChanged(nameof(RecommenderCount));
        OnPropertyChanged(nameof(Metrics));
    }
    public string Name => Candidate.Card?.Name ?? Candidate.Name;
    public string? Description => Candidate.Card?.Description;
    public int RecommenderCount => Candidate.RecommenderCount;
    public TextValue Metrics => TextValue.Resource("DiscoveryNetworkMetrics", TextValue.Number(RecommenderCount, "N0"),
        Candidate.Card?.MemberCount is { } members ? TextValue.Number(members, "N0") : TextValue.Raw("—"),
        Candidate.Card?.OnlineCount is { } online ? TextValue.Number(online, "N0") : TextValue.Raw("—"));
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => System.Globalization.StringInfo.GetNextTextElement(word).ToUpperInvariant()));
}

/// <summary>Separates localized captions from literal tags and language codes.</summary>
public sealed partial class DiscoveryFilterOption(string id, string name, Action? changed = null, int? count = null,
    bool literal = false) : ObservableObject
{
    public string Id { get; } = id;
    public TextValue Caption => literal || Count is not null ? TextValue.Raw(Name) : TextValue.Resource(Name);
    public string Name { get; } = name;
    public int? Count { get; } = count;
    public string DisplayName => Count is { } value ? $"{Name} ({value})" : Name;
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsSelected)) changed?.Invoke();
        base.OnPropertyChanged(e);
    }
}
