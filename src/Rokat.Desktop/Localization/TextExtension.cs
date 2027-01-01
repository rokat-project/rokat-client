using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;

namespace Rokat.Desktop.Localization;

/// <summary>Binds a resource or a presentation text description and refreshes it when the UI language changes.</summary>
public sealed class TextExtension : MarkupExtension
{
    public TextExtension(string key)
    {
        Key = key;
    }

    public TextExtension(BindingBase value)
    {
        Value = value;
    }

    public string? Key { get; }
    public BindingBase? Value { get; }
    public BindingBase? Argument { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Converter = new TextConverter(Key), Mode = BindingMode.OneWay };
        binding.Bindings.Add(CompiledBinding.Create((LocalizationService localization) => localization.Culture,
            source: LocalizationService.Current));
        if (Value is not null) binding.Bindings.Add(Value);
        if (Argument is not null) binding.Bindings.Add(Argument);
        return binding;
    }

    /// <summary>Reevaluates text descriptions whenever their data or the current culture changes.</summary>
    private sealed class TextConverter(string? key) : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Any(value => ReferenceEquals(value, Avalonia.AvaloniaProperty.UnsetValue))) return "";
            var value = key is not null ? TextValue.Resource(key, [.. values.Skip(1)]) :
                values.Count > 1 ? values[1] : null;
            return LocalizationService.Current.Render(value);
        }
    }
}
