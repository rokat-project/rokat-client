using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.Views.Onboarding;

namespace Rokat.Desktop.Views.Shell;

public sealed partial class MainWindow
{
    private Panel? _startupHost;

    internal void ShowStartup(StartupView startup, UpdateSettingsViewModel updates)
    {
        var workspace = (Control)Content!;
        Content = null;
        workspace.IsVisible = false;
        startup.RollbackNotice.DataContext = updates;
        Content = _startupHost = new Panel { Children = { workspace, startup } };
    }

    internal async Task RevealWorkspaceAsync()
    {
        if (_startupHost is not { } host) return;
        _startupHost = null;
        var workspace = host.Children[0];
        var startup = host.Children[1];
        using var inputBlock = new UiMotionInputBlock(startup);
        workspace.IsVisible = true;
        try
        {
            await UiMotion.Animate(startup, null, null, 0, UiMotion.Transform(1.04, 1.04),
                UiMotion.ExitDuration);
        }
        finally
        {
            host.Children.Remove(startup);
        }
    }
}
