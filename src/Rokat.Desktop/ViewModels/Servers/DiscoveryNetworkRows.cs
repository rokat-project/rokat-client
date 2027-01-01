using System.Collections.ObjectModel;
using Rokat.Client.Application.Network.Discovery;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Maintains verified Network rows and their order as recommendations arrive.</summary>
internal sealed class DiscoveryNetworkRows(Action changed)
{
    private readonly Dictionary<Guid, DiscoveryNetworkCandidate> _rows = [];
    public ObservableCollection<DiscoveryNetworkCandidate> NetworkResults { get; } = [];
    public bool TryGetValue(Guid id, out DiscoveryNetworkCandidate row) => _rows.TryGetValue(id, out row!);

    public void Remove(Guid id)
    {
        if (!_rows.Remove(id, out var row)) return;
        NetworkResults.Remove(row);
    }

    public void Clear()
    {
        _rows.Clear();
        NetworkResults.Clear();
    }

    public void ShowVerifiedCard(NetworkCandidate item)
    {
        // Votes only increase during one search. A row can move towards the top without
        // replacing the control that currently has keyboard focus.
        _rows.TryGetValue(item.InstanceId, out var row);
        var oldIndex = row is null ? NetworkResults.Count : NetworkResults.IndexOf(row);
        var low = 0;
        var high = oldIndex;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (NetworkCandidateComparer.Instance.Compare(NetworkResults[middle].Candidate, item) <= 0)
                low = middle + 1;
            else high = middle;
        }
        if (row is not null)
        {
            row.UpdateVotes(item);
            if (oldIndex != low) NetworkResults.Move(oldIndex, low);
            changed();
            return;
        }
        row = new DiscoveryNetworkCandidate(item);
        _rows.Add(item.InstanceId, row);
        NetworkResults.Insert(low, row);
        changed();
    }

}
