using Avalonia.Controls;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Provides shared avatar and banner editing controls with crop dialogs.</summary>
public sealed partial class ProfileMediaFields : UserControl
{
    public ProfileMediaFields()
    {
        InitializeComponent();
        this.AttachProfileCropEditors();
    }
}
