using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Displays the administration audit trail and scopes localized search to its attached view.</summary>
public sealed partial class AdministrationAuditView : UserControl
{
    private AdministrationAuditViewModel? _viewModel;

    public AdministrationAuditView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AdministrationAuditViewModel>(ObserveModel);
    }

    private void ObserveModel(AdministrationAuditViewModel? model)
    {
        if (ReferenceEquals(_viewModel, model)) return;
        _viewModel?.SetLocalizedSearchActive(false);
        _viewModel = model;
        _viewModel?.SetLocalizedSearchActive(true);
    }
}
