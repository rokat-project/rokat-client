using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Shell;

/// <summary>Compacts the voice dock against its available width or window height.</summary>
public sealed partial class VoiceSessionBar : UserControl
{
    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<VoiceSessionBar, bool>(nameof(IsCompact));

    private TopLevel? _owner;

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        private set => SetValue(IsCompactProperty, value);
    }

    public VoiceSessionBar()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateLayoutMode();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _owner = TopLevel.GetTopLevel(this);
        if (_owner is not null) _owner.PropertyChanged += OnOwnerChanged;
        UpdateLayoutMode();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_owner is not null) _owner.PropertyChanged -= OnOwnerChanged;
        _owner = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnOwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == TopLevel.ClientSizeProperty) UpdateLayoutMode();
    }

    private void UpdateLayoutMode()
    {
        IsCompact = Bounds.Width is > 0 and <= 180 || _owner?.ClientSize.Height is > 0 and <= 640;
        VoiceBarRoot.Classes.Set("compact", IsCompact);
        VoiceActions.Classes.Set("compact", IsCompact);
    }
}
