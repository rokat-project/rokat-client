using Avalonia.Controls;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Presents all affected editors together with the non-destructive action first.</summary>
public sealed partial class UnsavedChangesView : UserControl
{
    public UnsavedChangesView() => InitializeComponent();

    internal void FocusCancel() => KeepEditingButton.Focus();
}
