using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace Rokat.Desktop.Controls.Settings;

/// <summary>Keeps invalid numeric text editable while the form validates the draft instead of restoring a previous value.</summary>
public sealed class DraftNumberInput : NumericUpDown
{
    private string? _invalidText;

    public DraftNumberInput() => TextConverter = new DraftConverter(this);

    protected override Type StyleKeyOverride => typeof(NumericUpDown);
    public bool AllowFraction { get; init; }

    protected override void OnSpin(SpinEventArgs e)
    {
        // Spinner steps bypass the text converter and would overflow an integer binding.
        if (!AllowFraction && Value is { } number &&
            (e.Direction == SpinDirection.Increase ? number >= int.MaxValue : number <= int.MinValue)) return;
        base.OnSpin(e);
    }

    protected override void OnTextChanged(string? oldValue, string? newValue)
    {
        // NumericUpDown skips the converter when the user clears the field.
        if (string.IsNullOrEmpty(newValue)) _invalidText = null;
        base.OnTextChanged(oldValue, newValue);
    }

    /// <summary>Parses edits into nullable drafts and restores incomplete text on focus changes.</summary>
    private sealed class DraftConverter(DraftNumberInput input) : IValueConverter
    {
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not decimal number) return input._invalidText ?? string.Empty;
            input._invalidText = null;
            return number.ToString(input.AllowFraction ? "0.############################" : "0", input.NumberFormat);
        }

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var text = value as string;
            input._invalidText = null;
            if (input.AllowFraction)
            {
                if (decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        input.NumberFormat, out var number)) return number;
            }
            else if (int.TryParse(text, NumberStyles.Integer, input.NumberFormat, out var integer))
                return (decimal)integer;
            input._invalidText = text;
            return null;
        }
    }
}
