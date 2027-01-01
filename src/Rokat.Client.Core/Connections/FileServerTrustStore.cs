using System.Diagnostics;
using System.Text.Json;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Stores public server pins independently of the profile vault, including during first recovery.</summary>
public sealed class FileServerTrustStore : IServerTrustStore
{
    private const int MaximumPins = 4096;
    private const int MaximumBytes = 2 * 1024 * 1024;
    private readonly string _path;

    public FileServerTrustStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public async Task<IReadOnlyList<ServerTrustPin>> LoadTrustPinsAsync(CancellationToken cancellationToken = default)
    {
        using var gate = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates the whole batch before publishing it under an interprocess lock.</summary>
    public Task SaveTrustPinsAsync(IReadOnlyList<ServerTrustPin> pins,
        CancellationToken cancellationToken = default) =>
        PublishAsync(pins, null, cancellationToken);

    /// <summary>Keeps the lock until the vault commits. Restore the previous pins if publication fails.</summary>
    internal async Task PublishAsync(IReadOnlyList<ServerTrustPin> pins, Func<Task>? publish,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pins);
        using var gate = await LockAsync(cancellationToken).ConfigureAwait(false);
        var current = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var changed = false;
        foreach (var pin in pins)
        {
            if (pin is null || pin.Retired) throw new InvalidDataException("Invalid active server trust record.");
            var validated = ServerTrustPin.Create(pin.Address, pin.InstanceId, pin.IdentityKey);
            ServerTrustPin.RequireCompatible(current, validated);
            if (current.Contains(validated)) continue;
            current.Remove(validated with { Retired = true });
            current.Add(validated);
            changed = true;
        }
        if (current.Count > MaximumPins) throw new InvalidDataException("Too many server trust records.");
        if (!changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (publish is not null) await publish().ConfigureAwait(false);
            return;
        }
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = temporary + ".previous";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(output, current.ToArray(),
                    ProfileStoreJsonContext.Default.ServerTrustPinArray, cancellationToken).ConfigureAwait(false);
                if (output.Length > MaximumBytes) throw new InvalidDataException("Server trust store is too large.");
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (publish is null)
            {
                File.Move(temporary, _path, overwrite: true);
                return;
            }
            var replacing = File.Exists(_path);
            if (replacing) File.Replace(temporary, _path, backup);
            else File.Move(temporary, _path);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await publish().ConfigureAwait(false);
            }
            catch
            {
                if (replacing) File.Move(backup, _path, overwrite: true);
                else File.Delete(_path);
                throw;
            }
            // Once the vault has committed, stale backup cleanup must not report a failed publication.
            if (replacing)
            {
                try { File.Delete(backup); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Compares the exact active address binding, commits the profile change, then publishes the new pin.</summary>
    internal async Task ReplaceAsync(ServerTrustPin expected, ServerTrustPin candidate, Func<IReadOnlyList<ServerTrustPin>, Task> publishVault,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(publishVault);
        if (expected.Retired || candidate.Retired ||
            expected != ServerTrustPin.Create(expected.Address, expected.InstanceId, expected.IdentityKey) ||
            candidate != ServerTrustPin.Create(candidate.Address, candidate.InstanceId, candidate.IdentityKey) ||
            expected.Address != candidate.Address || expected.InstanceId == candidate.InstanceId ||
            expected.IdentityKey == candidate.IdentityKey)
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");

        using var gate = await LockAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var index = current.IndexOf(expected);
        if (index < 0 || current.Any(pin => pin.InstanceId == candidate.InstanceId ||
                                    pin.IdentityKey == candidate.IdentityKey))
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");

        var previous = current.ToArray();
        current[index] = expected with { Retired = true };
        ServerTrustPin.RequireCompatible(current, candidate);
        current.Add(candidate);
        if (current.Count > MaximumPins) throw new InvalidDataException("Too many server trust records.");

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(output, current.ToArray(),
                    ProfileStoreJsonContext.Default.ServerTrustPinArray, cancellationToken).ConfigureAwait(false);
                if (output.Length > MaximumBytes) throw new InvalidDataException("Server trust store is too large.");
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // The old pin remains authoritative until the old profile is durably hidden.
            // A failed rename leaves the profile recoverable but cannot authorize the replacement.
            await publishVault(previous).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<List<ServerTrustPin>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path)) return [];
        var info = new FileInfo(_path);
        if (info.Length > MaximumBytes) throw new InvalidDataException("Server trust store is too large.");
        await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        ServerTrustPin[]? pins;
        try
        {
            pins = await JsonSerializer.DeserializeAsync(input, ProfileStoreJsonContext.Default.ServerTrustPinArray,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid server trust store.", error); }
        if (pins is null || pins.Length > MaximumPins) throw new InvalidDataException("Invalid server trust store.");
        List<ServerTrustPin> result = [];
        foreach (var pin in pins)
        {
            if (pin is null) throw new InvalidDataException("Invalid server trust record.");
            var validated = ServerTrustPin.Create(pin.Address, pin.InstanceId, pin.IdentityKey) with { Retired = pin.Retired };
            ServerTrustPin.RequireCompatible(result, validated);
            if (result.Contains(validated) || result.Contains(validated with { Retired = !validated.Retired }))
                throw new InvalidDataException("Duplicate server trust record.");
            result.Add(validated);
        }
        return result;
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
