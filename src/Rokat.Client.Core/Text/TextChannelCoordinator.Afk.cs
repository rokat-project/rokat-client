namespace Rokat.Client.Core.Text;

/// <summary>Forwards one-minute client activity decisions over the existing authenticated realtime connection.</summary>
public sealed partial class TextChannelCoordinator
{
    private AfkSettingsDto _afkSettings = new(null);
    public AfkSettingsDto AfkSettings => Volatile.Read(ref _afkSettings);

    private Task OnAfkSettingsChangedAsync(AfkSettingsDto settings)
    {
        if (settings is { Version: > 0, TimeoutMinutes: > 0 } && settings.Version >= AfkSettings.Version)
        {
            Volatile.Write(ref _afkSettings, settings);
        }

        return Task.CompletedTask;
    }

    public async Task<AfkStateResponse> ReportActivityAsync(ReportActivityRequest request, CancellationToken ct)
    {
        var state = await _realtime.ReportActivityAsync(request, ct).ConfigureAwait(false);
        await OnAfkSettingsChangedAsync(state.Settings).ConfigureAwait(false);
        return state;
    }
}
