using Avalonia.Controls;

namespace Rokat.Desktop.Views.Video;

/// <summary>Hosts a stream independently of the main window on the desktop.</summary>
internal sealed partial class DetachedStreamWindow : Window
{
    public DetachedStreamWindow()
    {
        InitializeComponent();
    }
}
