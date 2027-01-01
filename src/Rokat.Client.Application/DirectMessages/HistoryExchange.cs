using System.Security.Cryptography;
using System.Text;
using Rokat.Client.Application.Connections;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Authenticates a single duplex history exchange between two specific device inboxes.</summary>
internal sealed class HistoryExchange : IDisposable
{
    private readonly Guid _local;
    private readonly Guid _profile;
    private readonly Guid _instance;
    private readonly bool _initiates;
    private readonly DeviceKeyAgreement _agreement = new();
    private DeviceChannel? _channel;
    private HistoryInventory? _inventory;
    private int _nextSend;
    private int _nextReceive;
    private bool _sentEnd;
    private bool _receivedEnd;
    private string? _outstanding;
    private string? _lastAck;

    internal Guid Id { get; }
    internal DirectMessageDeviceDto Peer { get; }
    internal int Received => _inventory?.Received ?? 0;
    internal int Total => _inventory?.Total ?? 0;
    internal bool Finished => _receivedEnd && _sentEnd && _outstanding is null;
    internal bool Established => _channel is not null;
    internal bool ReadyToSend => Established && !_sentEnd && _outstanding is null;

    internal HistoryExchange(ServerContext context, Guid local, DirectMessageDeviceDto peer, Guid? requestId = null)
    {
        _instance = context.InstanceId;
        _profile = context.UserId;
        _local = local;
        Peer = peer;
        _initiates = !requestId.HasValue;
        Id = requestId ?? Guid.NewGuid();
        if (Id != Guid.Empty && peer.InboxId != local && peer.DeviceId != context.DeviceId &&
            DirectDeviceIdentity.Verify(_instance, _profile, peer) &&
            peer.ProfilePublicKey == DirectDeviceIdentity.PublicKey(context.ProfileIdentityKey)) return;

        _agreement.Dispose();
        throw new CryptographicException();
    }

    private byte[] Transcript(string firstKey, string secondKey)
    {
        var (first, second) = _initiates ? (_local, Peer.InboxId) : (Peer.InboxId, _local);
        return Encoding.UTF8.GetBytes($"Rokat history\n{_instance:N}\n{_profile:N}\n{Id:N}\n{first:N}\n{second:N}\n" +
                                      $"{firstKey}\n{secondKey}");
    }

    private DeviceSyncFrame Sign(string privateKey, DeviceSyncKind kind, byte[] transcript)
    {
        using var key = DirectDeviceIdentity.Open(privateKey);
        var signature = Convert.ToBase64String(key.SignData(transcript, HashAlgorithmName.SHA256));
        return Frame(kind, 0, $"{_agreement.PublicKey}.{signature}");
    }

    internal DeviceSyncFrame Request(string privateKey)
    {
        if (!_initiates || Established) throw new InvalidOperationException();
        return Sign(privateKey, DeviceSyncKind.Request, Transcript(_agreement.PublicKey, string.Empty));
    }

    internal DeviceSyncFrame? Establish(DeviceSyncFrame frame, string privateKey)
    {
        Validate(frame);
        if (Established || frame.Sequence != 0 ||
            frame.Kind != (_initiates ? DeviceSyncKind.Confirm : DeviceSyncKind.Request))
            throw new InvalidDataException();
        var parts = frame.Payload.Split('.', 2);
        if (parts.Length != 2 || parts[0].Length > 256) throw new InvalidDataException();
        var firstKey = _initiates ? _agreement.PublicKey : parts[0];
        var secondKey = _initiates ? parts[0] : _agreement.PublicKey;
        if (!DirectDeviceIdentity.Verify(Peer.ProfilePublicKey, parts[1],
                Transcript(firstKey, _initiates ? secondKey : string.Empty))) throw new CryptographicException();
        var transcript = Transcript(firstKey, secondKey);
        _channel = _agreement.Establish(parts[0], transcript);
        return _initiates ? null : Sign(privateKey, DeviceSyncKind.Confirm, transcript);
    }

    internal DeviceSyncFrame? Next(DirectInboxState state)
    {
        if (!ReadyToSend) return null;
        _inventory ??= new HistoryInventory(state, _profile);
        if (_inventory.Next() is not { } part) return null;
        _sentEnd = part.Length == 0;
        var frame = Frame(_sentEnd ? DeviceSyncKind.Complete : DeviceSyncKind.Data, _nextSend, string.Empty);
        var payload = _channel!.Seal(part, Header(frame));
        _outstanding = AckPurpose(frame, payload);
        return frame with { Payload = payload };
    }

    internal async Task<DeviceSyncFrame?> ReceiveAsync(DeviceSyncFrame frame, DirectInboxState state,
        Func<IReadOnlyList<HistoryChange>, CancellationToken, Task> persist, CancellationToken token)
    {
        Validate(frame);
        var channel = _channel ?? throw new InvalidDataException();
        if (frame.Kind == DeviceSyncKind.Acknowledge)
        {
            if (frame.Sequence < _nextSend) return null;
            if (frame.Sequence != _nextSend || _outstanding is null ||
                !channel.VerifyProof(_outstanding, frame.Payload)) throw new CryptographicException();
            _outstanding = null;
            _nextSend++;
            return null;
        }

        if (frame.Kind is not (DeviceSyncKind.Data or DeviceSyncKind.Complete)) throw new InvalidDataException();
        if (frame.Sequence < _nextReceive)
        {
            if (frame.Sequence != _nextReceive - 1) return null;
            if (_lastAck is null || !channel.VerifyProof(AckPurpose(frame, frame.Payload), _lastAck))
                throw new CryptographicException();
            return Frame(DeviceSyncKind.Acknowledge, frame.Sequence, _lastAck);
        }
        if (_receivedEnd || frame.Sequence != _nextReceive) throw new InvalidDataException();
        var part = channel.Open(frame.Payload, Header(frame));
        _inventory ??= new HistoryInventory(state, _profile);
        if (frame.Kind == DeviceSyncKind.Complete)
        {
            if (part.Length != 0 || !_inventory.CanFinishReceiving) throw new InvalidDataException();
            _receivedEnd = true;
        }
        else
        {
            var changes = _inventory.Receive(part);
            if (changes.Count > 0) await persist(changes, token).ConfigureAwait(false);
        }
        // Only persisted changes enter the next connection's inventory if this acknowledgement is lost.
        _lastAck = channel.Proof(AckPurpose(frame, frame.Payload));
        _nextReceive++;
        return Frame(DeviceSyncKind.Acknowledge, frame.Sequence, _lastAck);
    }

    internal DeviceSyncFrame Cancel() => Frame(DeviceSyncKind.Cancel, 0, "cancel");

    private void Validate(DeviceSyncFrame frame)
    {
        if (frame.TransferId != Id || frame.InboxId != Peer.InboxId || frame.RecipientInboxId != _local ||
            frame.Sequence < 0 || frame.Payload is not { Length: > 0 and <= DeviceSyncLimits.MaxPayloadCharacters })
            throw new InvalidDataException();
    }

    private DeviceSyncFrame Frame(DeviceSyncKind kind, int sequence, string payload) =>
        new(_local, Peer.InboxId, Id, kind, sequence, payload);

    private static string Header(DeviceSyncFrame frame) =>
        FormattableString.Invariant($"{frame.InboxId:N}:{frame.RecipientInboxId:N}:{frame.TransferId:N}:{(int)frame.Kind}:{frame.Sequence}");

    private static string AckPurpose(DeviceSyncFrame frame, string payload) =>
        $"ack:{Header(frame)}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))}";

    public void Dispose()
    {
        _channel?.Dispose();
        _agreement.Dispose();
    }
}
