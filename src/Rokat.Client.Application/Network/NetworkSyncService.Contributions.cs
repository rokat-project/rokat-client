using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Application.Network;

public sealed partial class NetworkSyncService
{
    private static void SetDecision(NetworkJournal journal, bool participating, long decision)
    {
        journal.Participating = participating;
        journal.Decision = decision;
        foreach (var receipt in journal.Servers.Values)
            receipt.WithdrawalPending = !participating &&
                (receipt.WasSource || journal.ExplicitWithdrawal);
    }

    /// <summary>Collects decisions before the encrypted profile is merged and before any list is sent.</summary>
    private async Task<Dictionary<NetworkSession, NetworkContributionStateDto>> ReadDecisionsAsync(
        NetworkJournal journal, NetworkSession[] sources, CancellationToken token)
    {
        var states = new Dictionary<NetworkSession, NetworkContributionStateDto>();
        var decisions = await ReadIndependentAsync(sources, (source, ct) =>
            api.GetNetworkContributionAsync(source.Address, source.AccessToken, ct), token).ConfigureAwait(false);
        for (var index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            var receipt = journal.Servers[source.InstanceId];
            var remote = decisions[index].Value;
            if (remote is null || remote.Revision < 0 || remote.DecisionRevision is < 0 or long.MaxValue)
            {
                receipt.ContributionFailed = true;
                if (!journal.Participating) receipt.WithdrawalPending = true;
                continue;
            }
            receipt.ContributionFailed = false;
            states.Add(source, remote);
            if (journal.ExplicitWithdrawal && remote.Participating && remote.DecisionRevision >= journal.Decision)
                SetDecision(journal, false, remote.DecisionRevision == long.MaxValue - 1
                    ? remote.DecisionRevision : remote.DecisionRevision + 1);
            else if (remote.DecisionRevision > journal.Decision ||
                remote.DecisionRevision == journal.Decision && !remote.Participating && journal.Participating)
                SetDecision(journal, remote.Participating, remote.DecisionRevision);
        }
        return states;
    }

    private async Task ContributionsAsync(NetworkJournal journal, NetworkSession[] active,
        NetworkSession[] sources, Dictionary<NetworkSession, NetworkContributionStateDto> states,
        Guid? target, CancellationToken token)
    {
        retry:
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt != 0) states = await ReadDecisionsAsync(journal, sources, token).ConfigureAwait(false);
            var entries = journal.Participating && states.Count > 0
                ? await CandidateListAsync(active, journal.Document.VoteSeed, token).ConfigureAwait(false) : [];
            var digest = NetworkRecommendationCodec.ComputeDigest(entries);
            if (!journal.Participating)
            {
                foreach (var (session, state) in states)
                    journal.Servers[session.InstanceId].WithdrawalPending = state.Participating ||
                        state.DecisionRevision < journal.Decision;
            }
            await _store.SaveAsync(journal, token).ConfigureAwait(false);
            foreach (var (source, remote) in states)
            {
                if (target.HasValue && target != source.InstanceId && journal.Participating) continue;
                var decisionChanged = remote.DecisionRevision != journal.Decision ||
                                      remote.Participating != journal.Participating;
                if (!decisionChanged && (!journal.Participating ||
                    remote.Digest.AsSpan().SequenceEqual(digest) ||
                    remote.Digest is null && entries.Count == 0)) continue;
                var receipt = journal.Servers[source.InstanceId];
                try
                {
                    var request = new NetworkContributionRequest(Guid.NewGuid(), remote.Revision,
                        remote.DecisionRevision, decisionChanged ? journal.Participating : null, journal.Decision, entries);
                    var response = await api.WriteNetworkContributionAsync(source.Address, source.AccessToken, request, token)
                        .ConfigureAwait(false);
                    if (response.DecisionRevision != journal.Decision || response.Participating != journal.Participating ||
                        response.LastRequestId != request.RequestId || response.Revision <= remote.Revision)
                        throw new InvalidDataException();
                    receipt.WithdrawalPending = false;
                }
                catch (Exception error) when (Recoverable(error, token))
                {
                    receipt.ContributionFailed = true;
                    if (error is AppApiException { StatusCode: 409 } or AppApiException { ServerCode: "NetworkConflict" })
                        continue retry;
                }
            }

            if (states.Count > 0 && !journal.Servers.Values.Any(server => server.WithdrawalPending))
                journal.ExplicitWithdrawal = false;
            break;
        }
    }

    private static async Task<IReadOnlyList<byte[]>> CandidateListAsync(NetworkSession[] sessions,
        byte[] seed, CancellationToken token)
    {
        var candidates = sessions.Where(session => session.Info is
        {
            PasswordRequired: false,
            Network: { Enabled: true, Recommendations: true, Discoverable: true }
        })
            .OrderBy(session => session.InstanceId).ToArray();
        var checkedEntries = await ReadIndependentAsync<byte[]?>(candidates, async (session, ct) =>
        {
            var canonical = NetworkRecommendationCodec.NormalizePublicOrigin(session.Address.AbsoluteUri);
            if (!await ServerAddressPolicy.IsSupportedHostAsync(session.Address, ct).ConfigureAwait(false)) return null;
            var entry = NetworkRecommendationCodec.Encode(session.InstanceId, canonical, seed);
            return entry.Length <= 2048 ? entry : null;
        }, token).ConfigureAwait(false);
        return (byte[][])[.. checkedEntries.Select(result => result.Value).OfType<byte[]>()];
    }
}
