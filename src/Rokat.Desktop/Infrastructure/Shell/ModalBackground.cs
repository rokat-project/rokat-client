using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Applies the shared covered-surface style and retains it until all nested modal layers are closed.</summary>
public sealed partial class ModalBackground : AvaloniaObject
{
    private static readonly AttachedProperty<int> CoverCountProperty =
        AvaloniaProperty.RegisterAttached<ModalBackground, Control, int>("CoverCount");

    static ModalBackground()
    {
        IsCoveredProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
        CoverCountProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
    }

    private ModalBackground()
    {
    }

    [GeneratedAttachedProperty]
    public static partial bool GetIsCovered(Control control);

    private static void Update(Control control)
    {
        control.Classes.Set("modalCovered", GetIsCovered(control) || control.GetValue(CoverCountProperty) > 0);
    }

    public static IDisposable CoverWindow(Control foreground)
    {
        var targets = TopLevel.GetTopLevel(foreground) switch
        {
            Views.Shell.MainWindow main => main.ModalBackgroundTargets,
            Window { Content: Control content } when !ReferenceEquals(content, foreground) => [content],
            _ => []
        };
        return new CoverScope(targets);
    }

    internal static IDisposable? CoverPageActions(Control page) =>
        TopLevel.GetTopLevel(page) is Views.Shell.MainWindow main ? new CoverScope(main.PageActionTargets) : null;

    /// <summary>Balances modal coverage per surface so closing a child never removes its parent's background treatment.</summary>
    private sealed class CoverScope : IDisposable
    {
        private Control[]? _targets;

        public CoverScope(Control[] targets)
        {
            _targets = targets;
            foreach (var target in targets)
                target.SetValue(CoverCountProperty, target.GetValue(CoverCountProperty) + 1);
        }

        public void Dispose()
        {
            if (_targets is not { } targets) return;
            _targets = null;
            foreach (var target in targets)
                target.SetValue(CoverCountProperty, target.GetValue(CoverCountProperty) - 1);
        }
    }
}
