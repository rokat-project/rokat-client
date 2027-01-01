using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Shows one role permission with explicit deny, inherit and allow actions.</summary>
public sealed partial class ChannelPermissionRuleView : UserControl
{
    public static readonly StyledProperty<bool> CanEditProperty =
        AvaloniaProperty.Register<ChannelPermissionRuleView, bool>(nameof(CanEdit), true);

    public bool CanEdit
    {
        get => GetValue(CanEditProperty);
        set => SetValue(CanEditProperty, value);
    }

    public ChannelPermissionRuleView()
    {
        InitializeComponent();
    }
}
