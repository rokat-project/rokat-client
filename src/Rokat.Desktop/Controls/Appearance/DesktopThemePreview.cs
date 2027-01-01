using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.Controls.Appearance;

/// <summary>Draws a decorative palette preview without a visual tree or a binding for each miniature shape.</summary>
public sealed class DesktopThemePreview : Control
{
    public static readonly StyledProperty<DesktopThemeOption?> PaletteProperty =
        AvaloniaProperty.Register<DesktopThemePreview, DesktopThemeOption?>(nameof(Palette));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<DesktopThemePreview, CornerRadius>(nameof(CornerRadius));

    public DesktopThemeOption? Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    static DesktopThemePreview()
    {
        AffectsRender<DesktopThemePreview>(PaletteProperty, CornerRadiusProperty);
    }

    public override void Render(DrawingContext context)
    {
        if (Palette is not { } theme || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var width = Bounds.Width;
        var height = Bounds.Height;
        var navigation = width * .12;
        var channels = width * .28;
        var chatLeft = navigation + channels + 1;
        var chatWidth = width - chatLeft;
        var radius = CornerRadius.TopLeft;
        using var clip = context.PushClip(new Rect(Bounds.Size));

        Box(theme.PreviewPanel, 0, 0, width, 18);
        for (var index = 0; index < 3; index++)
            context.DrawEllipse(index == 0 ? theme.PreviewAccent : theme.PreviewBorder, null,
                new Point(10 + index * 7, 9), 2, 2);

        Box(theme.PreviewPanel, 0, 18, navigation, height - 18);
        Box(theme.PreviewAccent, 6, 28, navigation - 12, 12, radius);
        Box(theme.PreviewHover, 6, 47, navigation - 12, 12, radius);
        Box(theme.PreviewHover, 6, 66, navigation - 12, 12, radius);

        Box(theme.PreviewInset, navigation, 18, channels, height - 18);
        Box(theme.PreviewMuted, navigation + 6, 30, 32, 3);
        Box(theme.PreviewSelection, navigation + 6, 41, channels - 12, 12, radius);
        Box(theme.PreviewAccent, navigation + 11, 45, channels - 22, 4);
        Box(theme.PreviewMuted, navigation + 6, 61, 26, 3);
        Box(theme.PreviewMuted, navigation + 6, 72, 34, 3);

        Box(theme.PreviewChat, chatLeft, 18, chatWidth, height - 18);
        context.DrawEllipse(theme.PreviewAccent, null, new Point(chatLeft + 15, 35), 5, 5);
        Box(theme.PreviewText, chatLeft + 26, 31, chatWidth - 48, 3);
        Box(theme.PreviewMuted, chatLeft + 26, 39, chatWidth - 56, 3);
        context.DrawEllipse(theme.PreviewMuted, null, new Point(chatLeft + 15, 55), 5, 5);
        Box(theme.PreviewText, chatLeft + 26, 51, chatWidth - 56, 3);
        Box(theme.PreviewMuted, chatLeft + 26, 59, chatWidth - 36, 3);
        Box(theme.PreviewInputBorder, chatLeft + 8, height - 16, chatWidth - 16, 10, radius);
        Box(theme.PreviewInput, chatLeft + 9, height - 15, chatWidth - 18, 8, Math.Max(0, radius - 1));

        return;

        void Box(IBrush brush, double x, double y, double w, double h, double rounding = 0)
        {
            if (w > 0 && h > 0) context.DrawRectangle(brush, null, new Rect(x, y, w, h), rounding, rounding);
        }
    }
}
