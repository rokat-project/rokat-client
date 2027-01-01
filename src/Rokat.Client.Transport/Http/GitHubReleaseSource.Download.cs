using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Core.Updates;
using Rokat.Contracts.Updates;

namespace Rokat.Client.Transport.Http;

public sealed partial class GitHubReleaseSource
{
    /// <summary>Writes only authenticated client bytes to a caller-owned empty staging directory.</summary>
    public async Task<DownloadedRelease> DownloadAsync(StableRelease release, string directory,
        IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        if (_product != ReleaseManifestVerifier.Client || release.ExpiresAt <= now)
            throw new InvalidDataException("A fresh client release is required.");
        var verified = ReleaseManifestVerifier.Verify(release.Envelope, _product, _keys, now);
        lock (_sync)
        {
            if (_cached?.Envelope != release.Envelope)
                throw new InvalidDataException("The selected release has been superseded.");
        }
        var asset = verified.Assets.Single();
        var archive = Path.Combine(directory, asset.Name);
        var manifest = Path.Combine(directory, ReleaseManifestVerifier.ManifestName);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(45));
        var createdArchive = false;
        var createdManifest = false;
        try
        {
            try
            {
                await DownloadAttemptAsync(new Uri(asset.Url), false, asset.Size, asset.Sha256, archive,
                    progress, Created, lifetime.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (!lifetime.IsCancellationRequested)
            {
                if (createdArchive) { File.Delete(archive); createdArchive = false; }
                var mirror = new Uri($"https://rokat.net/updates/stable/{_product}/{asset.Sha256}/{asset.Name}");
                await DownloadAttemptAsync(mirror, true, asset.Size, asset.Sha256, archive,
                    progress, Created, lifetime.Token).ConfigureAwait(false);
            }
            await using var output = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            createdManifest = true;
            await JsonSerializer.SerializeAsync(output, release.Envelope, ReleaseJsonContext.Default.SignedRelease,
                lifetime.Token).ConfigureAwait(false);
            return new DownloadedRelease(archive, manifest);

            void Created() => createdArchive = true;
        }
        catch
        {
            if (createdArchive) File.Delete(archive);
            if (createdManifest) File.Delete(manifest);
            throw;
        }
    }

    /// <summary>Downloads and verifies one package from a single source.</summary>
    private async Task DownloadAttemptAsync(Uri address, bool mirror, long size, string sha256, string archive,
        IProgress<int>? progress, Action created, CancellationToken token)
    {
        progress?.Report(0);
        using var response = await OpenDownloadAsync(address, mirror, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is { } declaredLength)
        {
            if (declaredLength < size) throw new HttpRequestException("Package download incomplete.");
            if (declaredLength > size) throw new InvalidDataException("Package too large.");
        }
        Stream source;
        try { source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false); }
        catch (IOException error) { throw new HttpRequestException("Package stream unavailable.", error); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new HttpRequestException("Package stream unavailable."); }
        await using var sourceLifetime = source;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var target = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        created();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long length = 0;
            var percent = -1;
            while (true)
            {
                int count;
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                try { count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new HttpRequestException("Package download stalled."); }
                catch (IOException error) { throw new HttpRequestException("Package download interrupted.", error); }
                finally { idle.CancelAfter(Timeout.InfiniteTimeSpan); }
                if (count == 0) break;
                length += count;
                if (length > size) throw new InvalidDataException("Package too large.");
                hash.AppendData(buffer, 0, count);
                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                var next = (int)(length * 100 / size);
                if (percent != next) progress?.Report(percent = next);
            }
            if (length != size) throw new HttpRequestException("Package download incomplete.");
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
                throw new InvalidDataException("Package verification failed.");
            await target.FlushAsync(token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Bounds response header waits and forbids redirects from the mirror.</summary>
    private async Task<HttpResponseMessage> OpenDownloadAsync(Uri address, bool mirror, CancellationToken token)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
        headers.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (!mirror) return await OpenAssetAsync(address, headers.Token).ConfigureAwait(false);
            var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
            try
            {
                return (int)response.StatusCode is >= 300 and < 400
                    ? throw new InvalidDataException("Unexpected mirror redirect.")
                    : response.EnsureSuccessStatusCode();
            }
            catch { response.Dispose(); throw; }
        }
        catch (IOException error)
        { throw new HttpRequestException("Package response unavailable.", error); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new HttpRequestException("Package response timed out."); }
    }
}
