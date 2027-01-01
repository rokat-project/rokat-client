using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Fits the complete filename into one or two lines, abbreviating the middle rather than losing its identifying end.</summary>
public sealed class CatalogFileNameText : TextBlock
{
    public static readonly StyledProperty<string> FullNameProperty =
        AvaloniaProperty.Register<CatalogFileNameText, string>(nameof(FullName), string.Empty);

    private Measurement? _previous;

    public string FullName
    {
        get => GetValue(FullNameProperty);
        set => SetValue(FullNameProperty, value);
    }

    static CatalogFileNameText() => AffectsMeasure<CatalogFileNameText>(FullNameProperty);

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override Size MeasureOverride(Size availableSize)
    {
        var name = FullName ?? string.Empty;
        var width = Math.Max(0, availableSize.Width - Padding.Left - Padding.Right);
        var font = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var lines = Math.Max(1, MaxLines);
        var measurement = new Measurement(name, width, font, FontSize, LineHeight, TextWrapping, FlowDirection, lines);
        if (_previous != measurement)
        {
            _previous = measurement;
            var display = double.IsPositiveInfinity(width) ? name : Shorten(name, width, font, lines);
            if (Text != display) SetCurrentValue(TextProperty, display);
            AutomationProperties.SetName(this, name);
            ToolTip.SetTip(this, name);
        }
        return base.MeasureOverride(availableSize);
    }

    private string Shorten(string name, double width, Typeface font, int lines)
    {
        if (name.Length == 0 || Fits(name)) return name;

        // File names may contain supplementary characters and combining marks.
        // Never split a grapheme cluster to manufacture an abbreviated display.
        var starts = StringInfo.ParseCombiningCharacters(name);
        var low = 1;
        var high = starts.Length - 1;
        var best = "…";
        while (low <= high)
        {
            var retained = low + (high - low) / 2;
            // Keep at least the last twelve text elements when space permits, including the
            // extension and common variant suffixes. Give the rest to the visible beginning.
            var suffix = Math.Min(retained, Math.Max(12, (retained + 1) / 2));
            var prefix = retained - suffix;
            var candidate = name[..starts[prefix]] + "…" + name[starts[starts.Length - suffix]..];
            if (Fits(candidate))
            {
                best = candidate;
                low = retained + 1;
            }
            else high = retained - 1;
        }
        return best;

        bool Fits(string text)
        {
            using var layout = new TextLayout(text, font, FontSize, Foreground,
                textWrapping: TextWrapping, flowDirection: FlowDirection,
                maxWidth: width, lineHeight: LineHeight, maxLines: lines + 1);
            return layout.TextLines.Count <= lines && layout.WidthIncludingTrailingWhitespace <= width + 0.5;
        }
    }

    private readonly record struct Measurement(string Name, double Width, Typeface Typeface, double FontSize,
        double LineHeight, TextWrapping Wrapping, FlowDirection Direction, int Lines);
}
