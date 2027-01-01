using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks the outstanding permission requests of one profile without retaining manifests.</summary>
internal sealed class BotProposalInbox : IDisposable
{
    private readonly Dictionary<Guid, (string Hash, CancellationTokenSource Lifetime)> _pending = [];

    public int Count => _pending.Count;

    public void Apply(IReadOnlyList<BotInstallationDto> installations,
        Action<BotInstallationDto, CancellationToken> notify)
    {
        var current = installations.Where(BotIntegrationItem.RequiresApproval).ToDictionary(bot => bot.Id);
        foreach (var (id, previous) in _pending.ToArray())
        {
            if (current.TryGetValue(id, out var bot) && previous.Hash == bot.ProposedManifestHash) continue;
            _pending.Remove(id);
            previous.Lifetime.Cancel();
            previous.Lifetime.Dispose();
        }

        foreach (var bot in current.Values)
        {
            if (bot.ProposedManifestHash is not { Length: > 0 } hash || _pending.ContainsKey(bot.Id)) continue;
            var lifetime = new CancellationTokenSource();
            _pending.Add(bot.Id, (hash, lifetime));
            notify(bot, lifetime.Token);
        }
    }

    public void Dispose() => Apply([], static (_, _) => { });
}
