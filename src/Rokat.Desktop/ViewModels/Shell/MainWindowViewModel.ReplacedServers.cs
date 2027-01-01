using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Removes local preferences for a confirmed retired server.</summary>
public sealed partial class MainWindowViewModel
{
    private void ForgetServerFiles(ServerTrustPin pin, Guid userId)
    {
        if (userId == Guid.Empty) return;
        try { DesktopProfileFiles.ForgetServer(pin.Address, pin.InstanceId, userId); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.WriteSafeFailure(error, "ForgetServerFiles");
        }
    }

    private void ForgetServerPreferences(ServerTrustPin pin)
    {
        ShellPreferences.ForgetServer(pin);
        if (Voice is { } voice) voice.ForgetServerPreferences(pin.InstanceId);
        else DesktopParticipantVolumePreferences.Load().ForgetServer(pin.InstanceId);
        _navigationPreferences.ForgetServer(pin.InstanceId);
        try
        {
            _notificationPreferences?.ForgetServer(pin.InstanceId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.WriteSafeFailure(error, "ForgetServerNotificationPreferences");
        }
    }
}
