using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Preferences;
using Rokat.Platform.Windows.Diagnostics;
using Serilog;

namespace Rokat.Desktop.Services.Statistics;

/// <summary>Persists and delivers the single first-setup event independently of profile archives.</summary>
internal static partial class ClientInstallationStatistics
{
    private static string FilePath => DesktopDataDirectory.File("installation-statistics.json");

    internal static async Task<Guid?> PrepareAsync(ClientInstallation installation)
    {
        var current = Read();
        if (current is { State: not InstallationDeliveryState.Prepared }) return null;
        if (current?.CompletionNonce is { } existing && existing != Guid.Empty) return existing;
        var nonce = Guid.NewGuid();
        await WriteAsync(new InstallationStatisticsState(InstallationDeliveryState.Prepared,
            current?.Event ?? installation, CompletionNonce: nonce));
        return nonce;
    }

    private static async Task CommitAsync(OnboardingState onboarding)
    {
        if (Read() is not { State: InstallationDeliveryState.Prepared, CompletionNonce: { } nonce } current ||
            nonce == Guid.Empty || !onboarding.Completed || onboarding.InstallationCompletionNonce != nonce ||
            InstallationImportMarker.Exists) return;
        await WriteAsync(current with { State = InstallationDeliveryState.Ready });
    }

    /// <summary>Persists completion only after the matching local event has been prepared.</summary>
    internal static async Task CompleteAsync(OnboardingState onboarding, ClientInstallation? installation)
    {
        var previousCompleted = onboarding.Completed;
        var previousLink = onboarding.ConnectionLink;
        var previousNonce = onboarding.InstallationCompletionNonce;
        var nonce = previousNonce;
        if (!previousCompleted)
        {
            nonce = installation is not null && !InstallationImportMarker.Exists
                ? await PrepareAsync(installation)
                : null;
        }
        onboarding.Completed = true;
        onboarding.ConnectionLink = null;
        onboarding.InstallationCompletionNonce = nonce;
        try
        {
            await onboarding.SaveCompletionAsync();
        }
        catch
        {
            onboarding.Completed = previousCompleted;
            onboarding.ConnectionLink = previousLink;
            onboarding.InstallationCompletionNonce = previousNonce;
            throw;
        }
        if (nonce is null) return;
        try
        {
            await CommitAsync(onboarding);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // The matching completion nonce lets the next launch finish preparing delivery.
            Log.Logger.WriteSafeFailure(error, "CommitClientInstallationStatistics");
        }
    }

    internal static Task Start(OnboardingState onboarding, CancellationToken lifetime,
        HttpMessageHandler? transport = null, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        return Task.Run(async () =>
        {
            try
            {
                var current = Read();
                if (current is { State: InstallationDeliveryState.Prepared })
                {
                    await CommitAsync(onboarding);
                    current = Read();
                }
                if (current is not { State: InstallationDeliveryState.Ready, Event: not null })
                    return;

                using var handler = transport ?? new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    UseDefaultCredentials = false
                };
                using var http = new HttpClient(handler);
                http.Timeout = TimeSpan.FromSeconds(15);
                var attempt = 0;
                var delayAsync = wait ?? Task.Delay;
                while (!lifetime.IsCancellationRequested)
                {
                    TimeSpan? retry = null;
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Post, InstallationEndpoint.Url);
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(current.Event,
                            InstallationStatisticsJsonContext.Default.ClientInstallation);
                        try
                        {
                            request.Content = new ByteArrayContent(bytes);
                            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                                lifetime);
                            switch (response.StatusCode)
                            {
                                case HttpStatusCode.NoContent:
                                    await WriteAsync(new InstallationStatisticsState(
                                        InstallationDeliveryState.Delivered, null));
                                    return;
                                case HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
                                    HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType:
                                    await WriteAsync(current with
                                    {
                                        State = InstallationDeliveryState.Rejected,
                                        RejectionStatus = (int)response.StatusCode
                                    });
                                    Log.Warning("Client installation statistics rejected. StatusCode={StatusCode}",
                                        (int)response.StatusCode);
                                    return;
                                default:
                                    retry = RetryAfter(response, DateTimeOffset.UtcNow);
                                    break;
                            }
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(bytes);
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
                                                  IOException or UnauthorizedAccessException)
                    {
                        if (lifetime.IsCancellationRequested) return;
                    }

                    var backoff = TimeSpan.FromSeconds(Math.Min(21600, 30 * Math.Pow(2, Math.Min(attempt++, 10))));
                    var delay = retry is { } requested && requested > backoff ? requested : backoff;
                    delay += TimeSpan.FromSeconds(Random.Shared.Next(0, 10));
                    while (delay > TimeSpan.FromDays(1))
                    {
                        await delayAsync(TimeSpan.FromDays(1), lifetime);
                        delay -= TimeSpan.FromDays(1);
                    }
                    await delayAsync(delay, lifetime);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                Log.Logger.WriteSafeFailure(error, "ClientInstallationStatistics");
            }
        }, CancellationToken.None);
    }

    internal static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        return header?.Delta ?? (header?.Date is { } date ? date - now : null);
    }

    internal static ClientInstallation Create(TimeSpan? duration, string language, string connectionResult,
        string connectionInput, int? displayPixels, double? displayScale)
    {
        var os = Environment.OSVersion.Version;
        var platform = !OperatingSystem.IsWindows() ? "unknown" :
            os.Major != 10 ? "windows-other" : os.Build >= 22000 ? "windows-11" : "windows-10";
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => "other"
        };
        var version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0];
        if (version is null || !VersionPattern().IsMatch(version))
            version = "unknown";

        return new ClientInstallation(Guid.NewGuid(), version, platform, architecture,
            language is "ru" or "en" ? language : "unknown", DurationClass(duration),
            "unknown", CpuClass(Environment.ProcessorCount), MemoryClass(WindowsInstallationMemory.ReadTotalBytes()),
            DisplayClass(displayPixels), ScaleClass(displayScale), "unknown", "unknown", connectionResult, connectionInput);
    }

    internal static string DurationClass(TimeSpan? value) => value is not { } duration || duration < TimeSpan.Zero
        ? "unknown" : duration.TotalMinutes < 1 ? "lt1" : duration.TotalMinutes < 3 ? "1-3" :
            duration.TotalMinutes < 5 ? "3-5" : "5plus";

    internal static string CpuClass(int count) => count <= 0 ? "unknown" : count < 4 ? "lt4" :
        count < 8 ? "4-7" : count < 16 ? "8-15" : "16plus";

    internal static string MemoryClass(ulong? bytes) => bytes is null or 0 ? "unknown" :
        bytes < 8UL * 1024 * 1024 * 1024 ? "lt8" : bytes < 16UL * 1024 * 1024 * 1024 ? "8-15" :
            bytes < 32UL * 1024 * 1024 * 1024 ? "16-31" : "32plus";

    internal static string DisplayClass(int? pixels) => pixels is null or <= 0 ? "unknown" :
        pixels < 1080 ? "hd" : pixels < 1440 ? "fhd" : pixels < 2160 ? "qhd" : "4k-plus";

    internal static string ScaleClass(double? scale) => scale is null || !double.IsFinite(scale.Value) || scale <= 0
        ? "unknown" : Math.Abs(scale.Value - 1) < 0.001 ? "100" :
            Math.Abs(scale.Value - 1.25) < 0.001 ? "125" : scale >= 1.5 ? "150plus" : "other";

    private static InstallationStatisticsState? Read()
    {
        var state = DesktopJsonFile.Read(FilePath, InstallationStatisticsJsonContext.Default.InstallationStatisticsState);
        if (state is null && File.Exists(FilePath))
            throw new InvalidDataException("The installation statistics state could not be read.");
        if (state is not null && (!Enum.IsDefined(state.State) ||
            state.State != InstallationDeliveryState.Delivered && (state.Event is null ||
                state.Event.EventId == Guid.Empty || string.IsNullOrWhiteSpace(state.Event.Version) ||
                string.IsNullOrWhiteSpace(state.Event.Platform) || string.IsNullOrWhiteSpace(state.Event.Architecture) ||
                string.IsNullOrWhiteSpace(state.Event.Language) || string.IsNullOrWhiteSpace(state.Event.SetupDuration) ||
                string.IsNullOrWhiteSpace(state.Event.GpuVendor) || string.IsNullOrWhiteSpace(state.Event.CpuClass) ||
                string.IsNullOrWhiteSpace(state.Event.MemoryClass) || string.IsNullOrWhiteSpace(state.Event.DisplayClass) ||
                string.IsNullOrWhiteSpace(state.Event.ScaleClass) || string.IsNullOrWhiteSpace(state.Event.HardwareH264) ||
                string.IsNullOrWhiteSpace(state.Event.HardwareAv1) || string.IsNullOrWhiteSpace(state.Event.ConnectionResult) ||
                string.IsNullOrWhiteSpace(state.Event.ConnectionInput))))
            throw new InvalidDataException("The installation statistics state is incomplete.");
        return state;
    }

    private static async Task WriteAsync(InstallationStatisticsState state)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state,
            InstallationStatisticsJsonContext.Default.InstallationStatisticsState);
        try
        {
            await DesktopProfileFiles.WriteAsync(FilePath, bytes, replace: true, CancellationToken.None);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    [GeneratedRegex(@"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(-(alpha|beta|rc|preview)\.[0-9]{1,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}

internal enum InstallationDeliveryState { Prepared, Ready, Delivered, Rejected }

internal sealed record InstallationStatisticsState(InstallationDeliveryState State, ClientInstallation? Event,
    int? RejectionStatus = null, Guid? CompletionNonce = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InstallationStatisticsState))]
[JsonSerializable(typeof(ClientInstallation))]
internal partial class InstallationStatisticsJsonContext : JsonSerializerContext;
