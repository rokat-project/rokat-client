using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Builds activity reports from the app-wide clock using this server's current timeout.</summary>
public sealed partial class TextChatViewModel
{
    internal async Task<AfkStateResponse?> ReportActivityAsync(Guid? voiceSessionId, CancellationToken ct)
    {
        if (_coordinator.State != Client.Core.Text.TextConnectionState.Connected) return null;
        var settings = _coordinator.AfkSettings;
        return await _coordinator.ReportActivityAsync(new ReportActivityRequest(Guid.NewGuid(),
            ClientActivityTracker.Shared.IsActive(settings.TimeoutMinutes),
            voiceSessionId, settings.Version, ClientActivityTracker.Shared.InteractionAgeMilliseconds(settings.TimeoutMinutes)),
            ct).ConfigureAwait(false);
    }
}
