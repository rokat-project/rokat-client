using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Options;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Transport.Generated;

namespace Rokat.Client.Transport.Realtime;

/// <summary>Measures encoded SignalR messages while delegating protocol behavior to the standard JSON implementation.</summary>
internal sealed class CountingHubProtocol(Uri address, NetworkTrafficMeter meter) : IHubProtocol
{
    private readonly JsonHubProtocol _inner = CreateProtocol();
    private readonly NetworkTrafficMeter.ServerTraffic _traffic = meter.ForServer(address);
    public string Name => _inner.Name;
    public int Version => _inner.Version;
    public TransferFormat TransferFormat => _inner.TransferFormat;

    public bool IsVersionSupported(int version)
    {
        return _inner.IsVersionSupported(version);
    }

    public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder,
        [NotNullWhen(true)] out HubMessage? message)
    {
        var before = input.Length;
        var result = _inner.TryParseMessage(ref input, binder, out message);
        _traffic.Received(before - input.Length);
        return result;
    }

    public void WriteMessage(HubMessage message, IBufferWriter<byte> output)
    {
        _inner.WriteMessage(message, new CountingWriter(output, _traffic));
    }

    public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message)
    {
        var bytes = _inner.GetMessageBytes(message);
        _traffic.Sent(bytes.Length);
        return bytes;
    }

    private static JsonHubProtocol CreateProtocol()
    {
        var options = new JsonHubProtocolOptions
        {
            PayloadSerializerOptions = { TypeInfoResolver = AppApiJsonContext.Default }
        };
        return new JsonHubProtocol(Options.Create(options));
    }

    /// <summary>Counts committed protocol bytes without copying or retaining the serialization buffer.</summary>
    private sealed class CountingWriter(IBufferWriter<byte> inner, NetworkTrafficMeter.ServerTraffic traffic)
        : IBufferWriter<byte>
    {
        public void Advance(int amount)
        {
            inner.Advance(amount);
            traffic.Sent(amount);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            return inner.GetMemory(sizeHint);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            return inner.GetSpan(sizeHint);
        }
    }
}
