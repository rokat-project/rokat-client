using Avalonia.Controls;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Reports a local rollback even when the profile is locked, no servers are selected or the network is offline.</summary>
public sealed partial class UpdateRecoveryNotice : UserControl
{
    public UpdateRecoveryNotice() => InitializeComponent();
}
