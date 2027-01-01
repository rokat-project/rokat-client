using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Hosts the file player's existing controls while the video is fullscreen.</summary>
internal sealed partial class FileVideoFullscreenWindow : Window
{
    public FileVideoFullscreenWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Release the player before UiScale unsubscribes and the owner reattaches it.
        Content = null;
        base.OnClosed(e);
    }
}
