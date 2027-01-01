using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Observes the active owner's quota independently of the settings panel and profile synchronization.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly NetworkQuotaMonitor _quotaMonitor;

    [ObservableProperty] public partial TextValue? NetworkQuotaNotice { get; private set; }
    [ObservableProperty] public partial bool IsNetworkQuotaUrgent { get; private set; }

    [RelayCommand]
    private void DismissNetworkQuota() => _quotaMonitor.Dismiss();

    [RelayCommand]
    private void OpenNetworkStorage()
    {
        if (AdminClient?.CanOpenSection("network") != true || DeferSettingsExit(OpenNetworkStorage)) return;
        OpenAdministration();
        if (!IsAdministrationOpen || Administration is not { } panel) return;
        panel.RefreshNavigationAccess();
        panel.SelectSectionCommand.Execute(panel.Sections.First(item => item.Id == "network"));
        if (panel.ShowNetwork) DismissNetworkQuota();
    }
}
