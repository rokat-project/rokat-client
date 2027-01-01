using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rokat.Client.Application.Connections;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Exchanges exact sets of record digests, including noncontiguous changes and revised receipts.</summary>
internal sealed class HistoryInventory
{
    private const byte MoreDigests = 0;
    private const byte FinalDigests = 1;
    private const byte Records = 2;
    private const int DigestSize = 32;
    private const int LengthSize = sizeof(ushort);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Dictionary<Digest, HistoryChange> _missing = [];
    private readonly List<Digest> _available = [];
    private int _manifestPosition;
    private bool _sentManifest;
    private bool _receivedManifest;
    private int _nextRecord;
    private int? _outgoingTotal;
    private int? _incomingTotal;

    internal int Received { get; private set; }
    internal int Total => _incomingTotal ?? 0;
    internal bool CanFinishReceiving => _receivedManifest && Received == Total;

    internal HistoryInventory(DirectInboxState state, Guid owner)
    {
        foreach (var change in HistoryChange.Capture(state, owner))
        {
            var bytes = Encode(change);
            var digest = Digest.Read(SHA256.HashData(bytes));
            if (_missing.TryAdd(digest, change)) _available.Add(digest);
        }
    }

    /// <summary>Produces a bounded manifest or data part. Null waits for the peer, empty ends the stream.</summary>
    internal byte[]? Next()
    {
        if (!_sentManifest)
        {
            var count = Math.Min((DeviceChannel.MaximumPart - 1) / DigestSize, _available.Count - _manifestPosition);
            var manifest = new byte[1 + count * DigestSize];
            for (var index = 0; index < count; index++)
                _available[_manifestPosition++].Write(manifest.AsSpan(1 + index * DigestSize, DigestSize));
            _sentManifest = _manifestPosition == _available.Count;
            manifest[0] = _sentManifest ? FinalDigests : MoreDigests;
            return manifest;
        }
        if (!_receivedManifest) return null;
        _outgoingTotal ??= _missing.Count;
        if (_missing.Count == 0) return [];

        var buffer = new byte[DeviceChannel.MaximumPart];
        buffer[0] = Records;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), _outgoingTotal.Value);
        var position = 1 + sizeof(int);
        while (_nextRecord < _available.Count)
        {
            var digest = _available[_nextRecord];
            if (_missing.TryGetValue(digest, out var item))
            {
                var bytes = Encode(item);
                if (position + LengthSize + bytes.Length > buffer.Length)
                {
                    if (position == 1 + sizeof(int)) throw new InvalidDataException();
                    break;
                }
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(position), checked((ushort)bytes.Length));
                position += LengthSize;
                bytes.CopyTo(buffer, position);
                position += bytes.Length;
                _missing.Remove(digest);
            }
            _nextRecord++;
        }
        return buffer[..position];
    }

    internal IReadOnlyList<HistoryChange> Receive(ReadOnlySpan<byte> part)
    {
        if (part.IsEmpty || part.Length > DeviceChannel.MaximumPart) throw new InvalidDataException();
        var kind = part[0];
        part = part[1..];
        if (kind is MoreDigests or FinalDigests)
        {
            if (_receivedManifest || part.Length % DigestSize != 0 || part.IsEmpty && kind == MoreDigests)
                throw new InvalidDataException();
            // The peer cannot grow our index. We only remove matches in the local snapshot.
            while (!part.IsEmpty)
            {
                _missing.Remove(Digest.Read(part));
                part = part[DigestSize..];
            }
            _receivedManifest = kind == FinalDigests;
            return [];
        }

        if (kind != Records || !_receivedManifest || !_sentManifest || part.Length <= sizeof(int))
            throw new InvalidDataException();
        var total = BinaryPrimitives.ReadInt32LittleEndian(part);
        part = part[sizeof(int)..];
        if (total < 1 || _incomingTotal.HasValue && _incomingTotal != total) throw new InvalidDataException();
        var changes = new List<HistoryChange>();
        while (!part.IsEmpty)
        {
            var record = Take(ref part);
            var metadata = Take(ref record);
            var change = JsonSerializer.Deserialize(metadata, DirectMessageJsonContext.Default.HistoryChange) ??
                         throw new InvalidDataException();
            if (change.Operation is { Value.Length: 0 } operation)
                change = change with { Operation = operation with { Value = StrictUtf8.GetString(record) } };
            else if (!record.IsEmpty || change.Operation is not null) throw new InvalidDataException();
            changes.Add(change);
        }
        if (changes.Count > total - Received) throw new InvalidDataException();
        _incomingTotal = total;
        Received += changes.Count;
        return changes;
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> input)
    {
        if (input.Length < LengthSize) throw new InvalidDataException();
        var length = BinaryPrimitives.ReadUInt16LittleEndian(input);
        input = input[LengthSize..];
        if (length == 0 || length > input.Length) throw new InvalidDataException();
        var result = input[..length];
        input = input[length..];
        return result;
    }

    // Keep the text as UTF-8 so even 4,000 non-ASCII characters fit without JSON escape expansion.
    private static byte[] Encode(HistoryChange change)
    {
        var value = change.Operation?.Value ?? string.Empty;
        if (value.Length != 0) change = change with { Operation = change.Operation! with { Value = string.Empty } };
        var metadata = JsonSerializer.SerializeToUtf8Bytes(change, DirectMessageJsonContext.Default.HistoryChange);
        var result = new byte[LengthSize + metadata.Length + StrictUtf8.GetByteCount(value)];
        BinaryPrimitives.WriteUInt16LittleEndian(result, checked((ushort)metadata.Length));
        metadata.CopyTo(result, LengthSize);
        StrictUtf8.GetBytes(value, result.AsSpan(LengthSize + metadata.Length));
        return result;
    }

    private readonly record struct Digest(Guid Low, Guid High)
    {
        internal static Digest Read(ReadOnlySpan<byte> data) => new(new Guid(data[..16]), new Guid(data[16..32]));

        internal void Write(Span<byte> data)
        {
            Low.TryWriteBytes(data[..16]);
            High.TryWriteBytes(data[16..]);
        }
    }
}
