using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Combines owner quota samples and panel reads without publishing stale or duplicate warnings.</summary>
internal sealed class NetworkQuotaMonitor(Func<AdministrationSession?> activeSession,
    Func<NetworkSettingsViewModel?> visibleSettings, Serilog.ILogger logger)
{
    private readonly NetworkQuotaAlerts _alerts = new();
    private CancellationTokenSource? _observation;
    private long _readingVersion;
    private NetworkQuotaLevel _level;

    public event Action<TextValue?, bool>? NoticeChanged;

    public void Refresh()
    {
        if (activeSession() is not { IsCancellationRequested: false } session ||
            !session.Client.CanOpenSection("network"))
        {
            Stop();
            return;
        }

        if (_observation is not null) return;
        _observation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _ = ObserveQuotaAsync(session, _observation);
    }

    public void Stop()
    {
        var current = _observation;
        _observation = null;
        current?.Cancel();
        Dismiss();
    }

    private async Task ObserveQuotaAsync(AdministrationSession session, CancellationTokenSource observation)
    {
        var client = session.Client;
        var token = observation.Token;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
            do
            {
                if (!client.CanOpenSection("network")) return;
                var version = _readingVersion;
                try
                {
                    var settings = visibleSettings();
                    var value = await client.ExecuteAsync((api, address, access, ct) =>
                        settings is not null ? api.GetNetworkSettingsAsync(address, access, ct)
                            : api.GetNetworkQuotaSummaryAsync(address, access, ct), token);
                    if (token.IsCancellationRequested || !ReferenceEquals(session, activeSession())) return;
                    if (version != _readingVersion || !client.CanOpenSection("network")) continue;
                    if (settings is not null && ReferenceEquals(settings, visibleSettings())) settings.UpdateUsage(value);
                    if (version == _readingVersion) Observe(value);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    // A missed sample must not interrupt the connection or reset the last confirmed level.
                    logger.WriteSafeFailure(error, "ReadNetworkQuota");
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(observation, _observation)) _observation = null;
            observation.Dispose();
        }
    }

    public void Observe(NetworkSettingsDto value)
    {
        if (activeSession() is not { IsCancellationRequested: false } session ||
            !session.Client.CanOpenSection("network") || session.Owner is not { IsConnected: true } server ||
            server.InstanceId != value.InstanceId || session.ProfileId != server.UserId) return;
        _readingVersion++;
        if (!_alerts.Observe(session.ProfileId, value, out var level))
        {
            if (level < _level) Dismiss();
            return;
        }
        _level = level;
        var notice = level == NetworkQuotaLevel.Full
            ? TextValue.Resource("NetworkOwnerFull", server.ServerName)
            : TextValue.Resource(level == NetworkQuotaLevel.Warning ? "NetworkOwnerWarning" : "NetworkOwnerCritical",
                server.ServerName, decimal.Floor(NetworkStorageUsage.From(value).Percent));
        NoticeChanged?.Invoke(notice, level >= NetworkQuotaLevel.Critical);
    }

    public void Dismiss()
    {
        _level = NetworkQuotaLevel.Normal;
        NoticeChanged?.Invoke(null, false);
    }
}
