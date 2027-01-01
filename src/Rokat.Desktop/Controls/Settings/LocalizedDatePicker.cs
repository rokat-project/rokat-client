using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Settings;

/// <summary>Keeps the native date picker's empty segments in the current interface language.</summary>
public sealed class LocalizedDatePicker : DatePicker
{
    protected override Type StyleKeyOverride => typeof(DatePicker);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LocalizationService.Current.PropertyChanged += OnLanguageChanged;
        UpdatePlaceholders();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LocalizationService.Current.PropertyChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalizationService.Culture)) UpdatePlaceholders();
    }

    private void UpdatePlaceholders()
    {
        Resources["StringDatePickerDayText"] = Strings.Get("DatePickerDay");
        Resources["StringDatePickerMonthText"] = Strings.Get("DatePickerMonth");
        Resources["StringDatePickerYearText"] = Strings.Get("DatePickerYear");
    }
}
