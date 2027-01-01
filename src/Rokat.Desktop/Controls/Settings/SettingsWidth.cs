using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Settings;

/// <summary>Tracks the width of each settings container once, independently of the number of rows in it.</summary>
public sealed class SettingsWidth : AvaloniaObject
{
    internal const double CompactNavigationWidth = 900;

    public static readonly AttachedProperty<bool> TrackBodyProperty =
        AvaloniaProperty.RegisterAttached<SettingsWidth, Control, bool>("TrackBody");

    static SettingsWidth()
    {
        TrackBodyProperty.Changed.AddClassHandler<Control>((control, _) =>
        {
            control.SizeChanged -= OnBodySizeChanged;
            var track = GetTrackBody(control);
            if (track) control.SizeChanged += OnBodySizeChanged;
            UpdateBody(control, track ? control.Bounds.Width : double.PositiveInfinity);
        });
    }

    public static bool GetTrackBody(Control control) => control.GetValue(TrackBodyProperty);
    public static void SetTrackBody(Control control, bool value) => control.SetValue(TrackBodyProperty, value);

    internal static void UpdateHost(Control host, double width)
    {
        host.Classes.Set("narrowSettings", width <= 1050);
        host.Classes.Set("compactSettings", width <= CompactNavigationWidth);
    }

    private static void OnBodySizeChanged(object? sender, SizeChangedEventArgs args) =>
        UpdateBody((Control)sender!, args.NewSize.Width);

    private static void UpdateBody(Control control, double width)
    {
        control.Classes.Set("compactAdminStats", width <= 680);
        control.Classes.Set("stackedAdminRows", width <= 620);
    }
}
