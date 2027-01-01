using System.Collections.Concurrent;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Core.Diagnostics;

public readonly record struct NetworkTrafficSnapshot(long Sent, long Received);

/// <summary>Collects application payload byte counts per server without keeping message contents or credentials.</summary>
public sealed class NetworkTrafficMeter
{
    private readonly ConcurrentDictionary<Uri, ServerTraffic> _servers = new();

    public NetworkTrafficSnapshot Read(Uri server)
    {
        return ForServer(server).Read();
    }

    public ServerTraffic ForServer(Uri server)
    {
        var address = new Uri(server.GetLeftPart(UriPartial.Authority));
        ServerContext.ValidateAddress(address);
        return _servers.GetOrAdd(address, static _ => new ServerTraffic());
    }

    /// <summary>Holds atomic counters shared by HTTP and realtime transports.</summary>
    public sealed class ServerTraffic
    {
        private long _sent, _received;

        public void Sent(long bytes)
        {
            Interlocked.Add(ref _sent, bytes);
        }

        public void Received(long bytes)
        {
            Interlocked.Add(ref _received, bytes);
        }

        public NetworkTrafficSnapshot Read()
        {
            return new NetworkTrafficSnapshot(Interlocked.Read(ref _sent), Interlocked.Read(ref _received));
        }
    }
}
