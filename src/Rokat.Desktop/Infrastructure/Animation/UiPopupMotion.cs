using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Keeps native flyout and context-menu surfaces alive for their exit, with an immediate-close path for invalidated content.</summary>
internal static class UiPopupMotion
{
    private static readonly ConditionalWeakTable<PopupFlyoutBase, CloseState> Flyouts = new();
    private static readonly ConditionalWeakTable<ContextMenu, CloseState> Menus = new();

    public static void Observe(Control control)
    {
        switch (control)
        {
            case Button { Flyout: PopupFlyoutBase flyout }:
                Attach(flyout);
                break;
            case ContextMenu menu:
                Menus.GetValue(menu, static target =>
                {
                    // ContextMenu.Close sets Popup.IsOpen=false even when Closing is cancelled;
                    // close the retained popup itself so a second property write cannot be ignored.
                    var state = new CloseState(() => target, () =>
                    {
                        if (target.Parent is Popup popup) popup.Close();
                        else target.Close();
                    });
                    target.Closing += state.OnClosing;
                    target.Opening += state.OnOpening;
                    target.Closed += (_, _) => state.Reset();
                    return state;
                });
                break;
        }
    }

    public static void Attach(PopupFlyoutBase flyout)
    {
        Flyouts.GetValue(flyout, static target =>
        {
            var state = new CloseState(() => target.Popup.Child, target.Hide);
            target.Closing += state.OnClosing;
            target.Opening += state.OnOpening;
            target.Closed += (_, _) => state.Reset();
            return state;
        });
    }

    public static void HideImmediately(PopupFlyoutBase flyout)
    {
        Attach(flyout);
        Flyouts.GetValue(flyout, _ => throw new InvalidOperationException()).CloseImmediately();
    }

    /// <summary>Serializes a popup exit and cancels stale completion when its owner opens it again.</summary>
    private sealed class CloseState(Func<Control?> surface, Action close)
    {
        private Control? _surface;
        private UiMotionInputBlock? _inputBlock;
        private bool _closing;
        private bool _allowClose;
        private int _revision;

        public void OnOpening(object? sender, EventArgs args)
        {
            Reset();
        }

        public void OnClosing(object? sender, CancelEventArgs args)
        {
            if (args.Cancel || _allowClose || !UiMotion.IsEnabled || surface() is not { } control ||
                !control.IsAttachedToVisualTree()) return;
            args.Cancel = true;
            if (_closing) return;
            _closing = true;
            _surface = control;
            _inputBlock = new UiMotionInputBlock(control);
            _ = CompleteCloseAsync(control, ++_revision);
        }

        private async Task CompleteCloseAsync(Control control, int revision)
        {
            await UiMotion.Animate(control, null, null, 0, UiMotion.Transform(y: 6), UiMotion.ExitDuration);
            if (_revision == revision && _closing) CloseImmediately();
        }

        public void CloseImmediately()
        {
            _allowClose = true;
            try
            {
                close();
            }
            finally
            {
                Reset();
            }
        }

        public void Reset()
        {
            ++_revision;
            _closing = false;
            _allowClose = false;
            if (_surface is { } control) UiMotion.Stop(control);
            _surface = null;
            _inputBlock?.Dispose();
            _inputBlock = null;
        }
    }
}
