using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Connections;

/// <summary>Wraps the profile key for hardware subsets accepted by the common one-difference rule.</summary>
public sealed class ProfileDeviceUnlock
{
    private const int SlotSize = 60;
    public const int WrappedKeySize = 1 + HardwareFingerprintPolicy.AllComponentsMask * SlotSize;
    private readonly IHardwareFingerprintProvider _hardware;
    private int _wrapIoFailureLogged;
    private int _unwrapIoFailureLogged;

    public ProfileDeviceUnlock(IHardwareFingerprintProvider hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        _hardware = hardware;
    }

    public async Task<byte[]> WrapAsync(byte[] profileKey, byte[] salt, CancellationToken cancellationToken)
    {
        var wrapped = new byte[WrappedKeySize];
        try
        {
            var components = await GetComponentsAsync(cancellationToken).ConfigureAwait(false);
            var baselineMask = HardwareFingerprintPolicy.Mask(components.Keys);
            wrapped[0] = (byte)baselineMask;
            for (var mask = 1; mask <= HardwareFingerprintPolicy.AllComponentsMask; mask++)
            {
                if (!HardwareFingerprintPolicy.CanMatchSubset(baselineMask, baselineMask, mask)) continue;
                var key = BindingKey(components, mask, salt);
                try
                {
                    var slot = wrapped.AsSpan(1 + (mask - 1) * SlotSize, SlotSize);
                    RandomNumberGenerator.Fill(slot[..12]);
                    using var cipher = new AesGcm(key, 16);
                    cipher.Encrypt(slot[..12], profileKey, slot[28..], slot.Slice(12, 16),
                        AssociatedData(salt, baselineMask, mask));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            Interlocked.Exchange(ref _wrapIoFailureLogged, 0);
            return wrapped;
        }
        catch (IOException exception)
        {
            if (Interlocked.Exchange(ref _wrapIoFailureLogged, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "ProfileDeviceUnlock", stage: "WrapFingerprint",
                    failureCode: "DeviceFingerprintUnavailable");
            return new byte[WrappedKeySize];
        }
        catch (UnauthorizedAccessException exception)
        {
            if (Interlocked.Exchange(ref _wrapIoFailureLogged, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "ProfileDeviceUnlock", stage: "WrapFingerprint",
                    failureCode: "DeviceFingerprintUnavailable");
            return new byte[WrappedKeySize];
        }
    }

    public async Task<byte[]?> TryUnwrapAsync(byte[] wrapped, byte[] salt, CancellationToken cancellationToken)
    {
        if (wrapped.Length != WrappedKeySize || wrapped[0] == 0 ||
            wrapped[0] > HardwareFingerprintPolicy.AllComponentsMask) return null;
        try
        {
            var components = await GetComponentsAsync(cancellationToken).ConfigureAwait(false);
            var candidateMask = HardwareFingerprintPolicy.Mask(components.Keys);
            for (var mask = 1; mask <= HardwareFingerprintPolicy.AllComponentsMask; mask++)
            {
                if (!HardwareFingerprintPolicy.CanMatchSubset(wrapped[0], candidateMask, mask)) continue;
                var key = BindingKey(components, mask, salt);
                var profileKey = new byte[32];
                try
                {
                    var slot = wrapped.AsSpan(1 + (mask - 1) * SlotSize, SlotSize);
                    using var cipher = new AesGcm(key, 16);
                    cipher.Decrypt(slot[..12], slot[28..], slot.Slice(12, 16), profileKey,
                        AssociatedData(salt, wrapped[0], mask));
                    var result = profileKey;
                    profileKey = null;
                    Interlocked.Exchange(ref _unwrapIoFailureLogged, 0);
                    return result;
                }
                catch (CryptographicException)
                {
                    /* Try another eligible subset; none may bypass the common rule. */
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                    if (profileKey is not null) CryptographicOperations.ZeroMemory(profileKey);
                }
            }

            Interlocked.Exchange(ref _unwrapIoFailureLogged, 0);
            return null;
        }
        catch (IOException exception)
        {
            if (Interlocked.Exchange(ref _unwrapIoFailureLogged, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "ProfileDeviceUnlock", stage: "UnwrapFingerprint",
                    failureCode: "DeviceFingerprintUnavailable");
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            if (Interlocked.Exchange(ref _unwrapIoFailureLogged, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "ProfileDeviceUnlock", stage: "UnwrapFingerprint",
                    failureCode: "DeviceFingerprintUnavailable");
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<HardwareComponentKind, string>> GetComponentsAsync(
        CancellationToken cancellationToken)
    {
        return GetComponents(await ReadFingerprintAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task<HardwareFingerprintDto> ReadFingerprintAsync(CancellationToken cancellationToken)
    {
        // A password entry must collect again: automatic unlock may have observed a transient
        // empty or incomplete fingerprint. Reusing that snapshot would persist a broken binding.
        var fingerprint = await _hardware.GetAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return fingerprint.ToContract();
    }

    private static Dictionary<HardwareComponentKind, string> GetComponents(HardwareFingerprintDto fingerprint)
    {
        return fingerprint.Components.ToDictionary(component => component.Kind, component => component.Value);
    }

    private static byte[] BindingKey(IReadOnlyDictionary<HardwareComponentKind, string> components, int mask,
        byte[] salt)
    {
        var document = new DeviceBindingDocument("Rokat hardware subset unlock v1",
            [.. HardwareFingerprintPolicy.Kinds
                .Where(kind => (HardwareFingerprintPolicy.Mask([kind]) & mask) != 0)
                .Select(kind => new DeviceBindingComponent(kind, components[kind]))]);
        var canonical = JsonSerializer.SerializeToUtf8Bytes(document,
            DeviceBindingJsonContext.Default.DeviceBindingDocument);
        byte[]? digest = null;
        try
        {
            digest = SHA256.HashData(canonical);
            return HMACSHA256.HashData(digest, salt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(canonical);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static byte[] AssociatedData(byte[] salt, int baselineMask, int subsetMask)
    {
        return [.. salt, (byte)baselineMask, (byte)subsetMask];
    }
}

internal sealed record DeviceBindingDocument(
    [property: JsonPropertyOrder(0)] string Purpose,
    [property: JsonPropertyOrder(1)] DeviceBindingComponent[] Components);

internal sealed record DeviceBindingComponent(
    [property: JsonPropertyOrder(0)] HardwareComponentKind Kind,
    [property: JsonPropertyOrder(1)] string Value);

/// <summary>Provides reflection-free metadata for canonical device binding fingerprints.</summary>
[JsonSerializable(typeof(DeviceBindingDocument))]
internal sealed partial class DeviceBindingJsonContext : JsonSerializerContext;
