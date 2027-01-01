using Avalonia.Threading;
using Rokat.Client.Application.Network;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Validates connected server capabilities before each Network sync or discovery request.</summary>
internal sealed class NetworkSessionDirectory(IAppApi api, IEnumerable<ServerContextEntry> entries, CancellationToken lifetime)
{
    private readonly Dictionary<Guid, (ServerContext Context, string? Token, NetworkCapabilitiesDto? Flags, bool Password)> _observed = [];
    private readonly Dictionary<Guid, (ServerContext Context, DateTimeOffset At)> _validated = [];

    public event Action<ServerContextEntry, ServerInfoResponse>? CapabilitiesChanged;
    public event Action<Guid>? SourceRejected;
    public event Action<Uri, Guid, ServerInfoResponse?>? StatusChecked;

    public void Forget(Guid instanceId)
    {
        _observed.Remove(instanceId);
        _validated.Remove(instanceId);
    }

    public bool Observe(ServerContextEntry entry)
    {
        var context = entry.Context;
        var info = context.ServerInfo;
        var stamp = (context, entry.IsConnected ? context.SessionToken : null, info?.Network, info?.PasswordRequired == true);
        if (_observed.TryGetValue(entry.InstanceId, out var previous) && previous == stamp) return false;
        _observed[entry.InstanceId] = stamp;
        if (!entry.IsConnected || previous.Token != stamp.Item2 || !ReferenceEquals(previous.Context, context))
            _validated.Remove(entry.InstanceId);
        return true;
    }

    private IEnumerable<ServerContextEntry> EligibleEntries() =>
        entries.Where(e => e is { IsConnected: true, SetupRequired: false, Context.Hidden: false } &&
            e.UserId != Guid.Empty && !string.IsNullOrEmpty(e.Context.SessionToken));

    public async Task<NetworkSession[]> ReadAsync(bool refresh, CancellationToken token)
    {
        var contexts = EligibleEntries().Select(e => e.Context).ToArray();
        using var limit = new SemaphoreSlim(4);
        var tasks = contexts.Select(async context =>
        {
            await limit.WaitAsync(token);
            try { return await ReadSessionAsync(context, refresh, token); }
            finally { limit.Release(); }
        }).ToArray();
        var result = await Task.WhenAll(tasks);
        return [.. result.OfType<NetworkSession>()];
    }

    private async Task<NetworkSession?> ReadSessionAsync(ServerContext context, bool refresh, CancellationToken token)
    {
        var address = context.ServerAddress;
        var session = context.SessionToken;
        ServerContextEntry? CurrentEntry() => context.ServerAddress == address && session == context.SessionToken
            ? EligibleEntries().FirstOrDefault(entry => ReferenceEquals(entry.Context, context))
            : null;

        token.ThrowIfCancellationRequested();
        if (CurrentEntry() is null) return null;
        try
        {
            var info = context.ServerInfo;
            var previous = _validated.GetValueOrDefault(context.InstanceId);
            if (refresh || info is null || !ReferenceEquals(previous.Context, context) ||
                DateTimeOffset.UtcNow - previous.At >= TimeSpan.FromMinutes(1))
            {
                // Fail closed on this origin alone. A failed refresh must not make an older public flag usable.
                _validated.Remove(context.InstanceId);
                info = await api.GetServerInfoAsync(address, token);
                token.ThrowIfCancellationRequested();
                if (CurrentEntry() is not { } entry) return null;
                if (info.InstanceId != context.InstanceId || info.SetupRequired)
                {
                    SourceRejected?.Invoke(context.InstanceId);
                    StatusChecked?.Invoke(address, context.InstanceId, null);
                    return null;
                }
                context.ObserveRelease(info);
                var observation = _observed.GetValueOrDefault(context.InstanceId);
                if (observation.Flags != info.Network || observation.Password != info.PasswordRequired)
                    CapabilitiesChanged?.Invoke(entry, info);
                StatusChecked?.Invoke(address, context.InstanceId, info);
                _validated[context.InstanceId] = (context, DateTimeOffset.UtcNow);
            }
            if (CurrentEntry() is null || string.IsNullOrEmpty(session) || info.InstanceId != context.InstanceId)
                return null;
            return new NetworkSession(address, context.UserId, context.DeviceId, session, info);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is
            AppApiException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            if (CurrentEntry() is not null) StatusChecked?.Invoke(address, context.InstanceId, null);
            return null;
        }
    }

    public async Task<IReadOnlyList<NetworkDiscoverySource>> ReadDiscoverySourcesAsync(
        NetworkSyncService service, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        if (service.VoteSeed.IsEmpty) await service.InitializeAsync(linked.Token);
        return (NetworkDiscoverySource[])[.. EligibleEntries()
            .Select(item =>
            {
                var context = item.Context;
                var name = item.ServerName;
                var wasSource = context.ServerInfo?.Network is { Enabled: true, Recommendations: true };
                return new NetworkDiscoverySource(name, null, ct => Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (lifetime.IsCancellationRequested || !item.IsConnected || !ReferenceEquals(item.Context, context) ||
                        context.Hidden || context.SetupRequired) return null;
                    using var check = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
                    var verified = await ReadSessionAsync(context, refresh: true, check.Token);
                    if (verified is null) return wasSource ? new NetworkDiscoverySource(name, null) : null;
                    return service.Sources([verified]).SingleOrDefault();
                }));
            })];
    }
}
