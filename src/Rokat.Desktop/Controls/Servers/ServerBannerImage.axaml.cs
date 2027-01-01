using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Servers;

/// <summary>Shows the published icon or previews its draft crop with the server’s black matte.</summary>
public sealed partial class ServerBannerImage : UserControl
{
    public static readonly StyledProperty<bool> AnimateProperty =
        AvaloniaProperty.Register<ServerBannerImage, bool>(nameof(Animate), true);

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public ServerBannerImage() => InitializeComponent();
}
