using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Rokat.Client.Core.Transport;
using Rokat.Client.Core.Updates;
using Rokat.Contracts.Updates;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Http;

/// <summary>Resolves one product through the site and then GitHub. All concurrent readers share a single verification.</summary>
public sealed partial class GitHubReleaseSource : IDisposable
{
    private readonly string _product;
    private readonly string[] _keys;
    private readonly string? _cacheFile;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Lock _sync = new();
    private StableRelease? _cached;
    private Flight? _pending;
    private bool _disposed;

    public GitHubReleaseSource(ReleaseProduct product, IEnumerable<string> trustedKeys,
        string? cacheDirectory = null, HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        _product = product switch
        {
            ReleaseProduct.WindowsClient => ReleaseManifestVerifier.Client,
            ReleaseProduct.LinuxServer => ReleaseManifestVerifier.Server,
            _ => throw new ArgumentOutOfRangeException(nameof(product))
        };
        _clock = clock ?? TimeProvider.System;
        _keys = [.. trustedKeys];
        _cacheFile = cacheDirectory is null ? null : Path.Combine(cacheDirectory, $"{_product}.json");
        _http = new HttpClient(handler ?? CreateHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = ReleaseManifestVerifier.MaximumResponseBytes
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Rokat-Release-Check/1.0");
        _cached = ReadCache();
        if (IsCandidate && _cacheFile is not null && ReadCache(_cacheFile + ".installed") is { } installed)
            ClientBuild.ObserveVerifiedRelease(installed.Manifest);
        if (_cached is not null) RememberInstalled(_cached);
    }

    public ReleaseProduct Product => _product == ReleaseManifestVerifier.Client
        ? ReleaseProduct.WindowsClient : ReleaseProduct.LinuxServer;

    private static SocketsHttpHandler CreateHandler()
    {
        var handler = ServerHttpTransport.CreatePublicHandler();
        handler.ActivityHeadersPropagator = null;
        return handler;
    }

    public async Task<StableRelease> ReadAsync(CancellationToken cancellationToken, bool refresh = false)
    {
        var result = await ReadResultAsync(cancellationToken, refresh).ConfigureAwait(false);
        if (result.Error is { } error) ExceptionDispatchInfo.Throw(error);
        return result.Release!;
    }

    /// <summary>Classifies a failed check only after all configured sources fail; successful fallback clears the failure.</summary>
    public async Task<ReleaseCheckResult> ReadCheckAsync(CancellationToken cancellationToken, bool refresh = false)
    {
        var result = await ReadResultAsync(cancellationToken, refresh).ConfigureAwait(false);
        if (result.Error is { } error)
            ClientFailureDiagnostics.Record(error, "CheckStableRelease", stage: _product);
        return new ReleaseCheckResult(result.Release, result.Failure);
    }

    private async Task<ReadResult> ReadResultAsync(CancellationToken cancellationToken, bool refresh)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Flight flight;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending is null)
            {
                if (!refresh && _cached is { } cached && cached.ExpiresAt > _clock.GetUtcNow()) return ReadResult.Success(cached);
                _pending = new Flight();
                _pending.Result = FetchAsync(_pending.Cancellation.Token);
            }
            flight = _pending;
            flight.Readers++;
        }

        try
        {
            return await flight.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (--flight.Readers == 0)
                {
                    _pending = null;
                    if (!flight.Result.IsCompleted) flight.Cancellation.Cancel();
                    flight.Cancellation.Dispose();
                }
            }
        }
    }

    private async Task<ReadResult> FetchAsync(CancellationToken cancellationToken)
    {
        if (_keys.Length == 0)
            return ReadResult.Failed(new InvalidDataException("This build has no release trust anchors."),
                ReleaseCheckFailure.MissingKeys);
        try
        {
            StableRelease result;
            try
            {
                result = await ReadSiteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception siteError) when (!cancellationToken.IsCancellationRequested && IsReadFailure(siteError))
            {
                ClientFailureDiagnostics.Record(siteError, "ReadStableSite", stage: _product);
                try
                {
                    result = await ReadGitHubAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception githubError) when (!cancellationToken.IsCancellationRequested && IsReadFailure(githubError))
                {
                    var siteReason = Classify(siteError);
                    var githubReason = Classify(githubError);
                    return ReadResult.Failed(githubError,
                        siteReason == githubReason ? githubReason : ReleaseCheckFailure.Unknown);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A cancelled last reader can release its flight while an earlier fetch is completing.
                // Commit the version floor and its disk representation as one operation.
                ReleaseManifestVerifier.CheckSuccessor(_cached?.Manifest, result.Manifest);
                _cached = result;
                RememberInstalled(result);
                SaveCache(result);
            }
            if (!IsCandidate || !result.IsNewerThan(ClientBuild.Version)) return ReadResult.Success(result);

            // Latest may already have advanced when an earlier Stable is started for the first time.
            try
            {
                RememberInstalled(await ReadGitHubAsync(cancellationToken, $"tags/v{ClientBuild.Version}").ConfigureAwait(false));
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is InvalidDataException or HttpRequestException or IOException or OperationCanceledException)
            {
                ClientFailureDiagnostics.Record(error, "CheckInstalledRelease", stage: _product);
            }
            return ReadResult.Success(result);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsReadFailure(error))
        {
            return ReadResult.Failed(error, Classify(error));
        }
    }

    private async Task<StableRelease> ReadSiteAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var json = await _http.GetByteArrayAsync($"https://rokat.net/updates/stable/{_product}.json",
                timeout.Token).ConfigureAwait(false);
            var pointer = ReleaseManifestVerifier.ReadPointer(json, _product, _keys, _clock.GetUtcNow(), out var release);
            lock (_sync) ReleaseManifestVerifier.CheckSuccessor(_cached?.Manifest, release);
            return new StableRelease(release, pointer.Manifest, pointer.CheckedAt, pointer.ExpiresAt);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ReleaseTimeoutException(error);
        }
    }

    private static bool IsReadFailure(Exception error) =>
        error is InvalidDataException or HttpRequestException or IOException or OperationCanceledException;

    // Different sources can fail independently. Never infer an offline machine, absent release,
    // or specific cryptographic defect merely from a failed request or an exception string.
    private static ReleaseCheckFailure Classify(Exception error) => error switch
    {
        ReleaseTimeoutException => ReleaseCheckFailure.Timeout,
        HttpRequestException { InnerException: TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } }
            => ReleaseCheckFailure.Timeout,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => ReleaseCheckFailure.NoRelease,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => ReleaseCheckFailure.ServiceUnavailable,
        HttpRequestException { StatusCode: { } status } when (int)status is >= 500 and <= 599
            => ReleaseCheckFailure.ServiceUnavailable,
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError
        } => ReleaseCheckFailure.Network,
        InvalidDataException => ReleaseCheckFailure.VerificationFailed,
        _ => ReleaseCheckFailure.Unknown
    };

    private bool IsCandidate => _product == ReleaseManifestVerifier.Client &&
        ClientBuild.SupportsAutomaticUpdates && ClientBuild.Channel != "Stable";

    private void RememberInstalled(StableRelease release)
    {
        if (IsCandidate && ClientBuild.ObserveVerifiedRelease(release.Manifest) && _cacheFile is not null)
            SaveCache(release, _cacheFile + ".installed");
    }

    private async Task<StableRelease> ReadGitHubAsync(CancellationToken token, string route = "latest")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var json = await _http.GetByteArrayAsync(
                $"https://api.github.com/repos/rokat-project/{_product}/releases/{route}", timeout.Token).ConfigureAwait(false);
            var github = GitHubReleaseMetadata.Read(json, _product);
            using var response = await OpenAssetAsync(github.ManifestUrl, timeout.Token).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(ReleaseManifestVerifier.MaximumResponseBytes, timeout.Token)
                .ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            var release = github.Verify(bytes, _keys, now);
            return new StableRelease(release, JsonSerializer.Deserialize(bytes, ReleaseJsonContext.Default.SignedRelease)!,
                now, now + ReleaseManifestVerifier.CacheLifetime);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ReleaseTimeoutException(error);
        }
    }

    private async Task<HttpResponseMessage> OpenAssetAsync(Uri address, CancellationToken token)
    {
        var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect))
                return RequireAsset(response);

            var location = response.Headers.Location;
            response.Dispose();
            if (location is not
                {
                    IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0,
                    Host: "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
                })
                throw new InvalidDataException("Unexpected release asset redirect.");
            response = await _http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            return RequireAsset(response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static HttpResponseMessage RequireAsset(HttpResponseMessage response) =>
        (int)response.StatusCode is >= 300 and < 400
            ? throw new InvalidDataException("Unexpected release asset redirect.")
            : response.EnsureSuccessStatusCode();

    private StableRelease? ReadCache(string? path = null)
    {
        path ??= _cacheFile;
        if (path is null || !File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length > ReleaseManifestVerifier.MaximumResponseBytes)
                throw new InvalidDataException("Oversized stable cache.");
            var json = File.ReadAllBytes(path);
            var pointer = JsonSerializer.Deserialize(json, ReleaseJsonContext.Default.StablePointer)
                ?? throw new InvalidDataException("Empty stable cache.");
            var now = _clock.GetUtcNow();
            // Expired metadata still protects against accepting a lower version on the next launch.
            if (pointer.ExpiresAt > now.UtcDateTime)
                ReleaseManifestVerifier.ReadPointer(json, _product, _keys, now, out _);
            var release = ReleaseManifestVerifier.Verify(pointer.Manifest, _product, _keys, now);
            return new StableRelease(release, pointer.Manifest, pointer.CheckedAt, pointer.ExpiresAt);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ClientFailureDiagnostics.Record(error, "ReadStableCache", stage: _product);
            return null;
        }
    }

    private void SaveCache(StableRelease release, string? path = null)
    {
        path ??= _cacheFile;
        if (path is null) return;
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var pointer = new StablePointer(release.CheckedAt.UtcDateTime, release.ExpiresAt.UtcDateTime, release.Envelope);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(pointer, ReleaseJsonContext.Default.StablePointer));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ClientFailureDiagnostics.Record(error, "WriteStableCache", stage: _product);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                ClientFailureDiagnostics.Record(cleanup, "CleanStableCache", stage: _product);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _pending?.Cancellation.Cancel();
        }
        _http.Dispose();
    }

    private sealed record ReadResult(StableRelease? Release, ReleaseCheckFailure Failure, Exception? Error)
    {
        internal static ReadResult Success(StableRelease release) => new(release, ReleaseCheckFailure.None, null);
        internal static ReadResult Failed(Exception error, ReleaseCheckFailure failure) => new(null, failure, error);
    }

    /// <summary>Marks an observed source deadline distinctly from a user cancellation.</summary>
    private sealed class ReleaseTimeoutException(OperationCanceledException cause)
        : OperationCanceledException("Release source deadline expired.", cause, cause.CancellationToken);

    private sealed class Flight
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task<ReadResult> Result = null!;
        internal int Readers;
    }
}
