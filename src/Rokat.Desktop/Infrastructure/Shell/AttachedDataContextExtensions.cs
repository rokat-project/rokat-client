using Avalonia.Controls;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Routes a control's data context to its adapter only while the view is attached.</summary>
internal static class AttachedDataContextExtensions
{
    internal static void ObserveAttachedDataContext<T>(this Control control, Action<T?> observe) where T : class
    {
        var attached = false;
        control.DataContextChanged += (_, _) =>
        {
            if (attached) observe(control.DataContext as T);
        };
        control.AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            observe(control.DataContext as T);
        };
        control.DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            observe(null);
        };
    }
}
