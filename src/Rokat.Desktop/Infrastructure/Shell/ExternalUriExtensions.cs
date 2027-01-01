using Avalonia.Controls;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Opens a URI in the system handler when the desktop can launch it.</summary>
internal static class ExternalUriExtensions
{
    extension(TopLevel host)
    {
        internal Task LaunchUriIfAvailableAsync(Uri address) =>
            host.LaunchUriIfAvailableAsync(address, onUnavailable: null);

        internal async Task LaunchUriIfAvailableAsync(Uri address, Action<Exception>? onUnavailable)
        {
            try
            {
                await host.Launcher.LaunchUriAsync(address);
            }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException
                                              or System.ComponentModel.Win32Exception)
            {
                onUnavailable?.Invoke(error);
            }
        }
    }
}
