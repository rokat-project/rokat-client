using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Applies smooth wheel targets to every scroll viewer, including control templates.</summary>
public sealed class InertialScrolling : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<InertialScrolling, ScrollViewer, bool>("IsEnabled");

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new();

    private InertialScrolling()
    {
    }

    static InertialScrolling()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((viewer, _) =>
        {
            var state = State(viewer);
            if (!GetIsEnabled(viewer)) state.StopScrolling();
        });
    }

    public static bool GetIsEnabled(ScrollViewer viewer)
    {
        return viewer.GetValue(IsEnabledProperty);
    }

    public static void SetIsEnabled(ScrollViewer viewer, bool value)
    {
        viewer.SetValue(IsEnabledProperty, value);
    }

    internal static ScrollState State(ScrollViewer viewer)
    {
        return States.GetValue(viewer, control => new ScrollState(control));
    }

    /// <summary>Owns one viewer's wheel velocity and animation lifetime without retaining detached controls.</summary>
    internal sealed class ScrollState
    {
        private readonly ScrollViewer _viewer;
        private readonly WheelScrollMotion _motion = new();
        private TimeSpan? _lastFrame;
        private long _generation;
        private bool _up, _horizontal;

        public bool IsWheelScrolling { get; private set; }
        public event Action<bool>? WheelStarted;
        public event Action<bool>? WheelFinished;
        public event Action<double>? WheelStep;

        public ScrollState(ScrollViewer viewer)
        {
            _viewer = viewer;
            viewer.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
            viewer.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
            {
                if (args.Source is Visual source &&
                    (source is ScrollBar || source.GetVisualAncestors().OfType<ScrollBar>().Any())) StopScrolling();
            }, RoutingStrategies.Tunnel);
            viewer.AddHandler(InputElement.KeyDownEvent, (_, _) => StopScrolling(), RoutingStrategies.Tunnel);
            viewer.AddHandler(InputElement.ScrollGestureEvent, (_, _) => StopScrolling(), RoutingStrategies.Tunnel);
            viewer.AttachedToVisualTree += (_, _) => UiMotion.AnimationSettingsChanged += StopScrolling;
            viewer.DetachedFromVisualTree += (_, _) =>
            {
                UiMotion.AnimationSettingsChanged -= StopScrolling;
                StopScrolling();
            };
            if (viewer.IsAttachedToVisualTree()) UiMotion.AnimationSettingsChanged += StopScrolling;
        }

        public void StopScrolling()
        {
            _generation++;
            _motion.Reset();
            _lastFrame = null;
            if (!IsWheelScrolling) return;
            IsWheelScrolling = false;
            WheelFinished?.Invoke(_up);
        }

        private void OnWheel(object? sender, PointerWheelEventArgs args)
        {
            if (!GetIsEnabled(_viewer)) return;
            var horizontal = IsHorizontal(_viewer, args);
            var delta = Delta(args, horizontal);
            if (delta == 0) return;
            // Tunnel events reach the outer viewer first. Let a nested viewer
            // consume its own axis, and chain to the parent only at its edge.
            for (var current = args.Source as Visual; current is not null && !ReferenceEquals(current, _viewer);
                 current = current.GetVisualParent())
            {
                if (current is not ScrollViewer nested) continue;
                var nestedHorizontal = IsHorizontal(nested, args);
                if (HasRange(nested, nestedHorizontal) && (!nested.IsScrollChainingEnabled ||
                    CanScroll(nested, Delta(args, nestedHorizontal), nestedHorizontal))) return;
            }

            if (!CanScroll(_viewer, delta, horizontal))
            {
                StopScrolling();
                return;
            }

            if (!UiMotion.IsEnabled || Math.Abs(delta) < 1)
            {
                StopScrolling();
                // Keep native high-resolution trackpad and reduced-motion input.
                _up = delta > 0;
                WheelStarted?.Invoke(_up);
                WheelFinished?.Invoke(_up);
                return;
            }

            if (horizontal != _horizontal) StopScrolling();
            _horizontal = horizontal;
            _up = delta > 0;
            var wasScrolling = IsWheelScrolling;
            if (!wasScrolling) WheelStarted?.Invoke(_up);
            args.Handled = true;
            _motion.Push(delta);
            if (wasScrolling) return;
            IsWheelScrolling = true;
            _lastFrame = null;
            var generation = ++_generation;
            TopLevel.GetTopLevel(_viewer)?.RequestAnimationFrame(time => Advance(time, generation));
        }

        private void Advance(TimeSpan time, long generation)
        {
            if (generation != _generation || !IsWheelScrolling) return;
            if (!_viewer.IsEffectivelyVisible || !_viewer.IsAttachedToVisualTree())
            {
                StopScrolling();
                return;
            }

            // The first callback establishes the render clock. Inventing a 60 Hz step
            // here causes a visible initial jump, particularly on faster displays.
            var elapsed = _lastFrame is { } previous ? (time - previous).TotalSeconds : 0;
            _lastFrame = time;
            var step = _motion.Advance(elapsed);
            // Flush the preceding step before reading its offset: a virtualizing panel may
            // have corrected that offset while realizing rows with different heights.
            _viewer.UpdateLayout();
            var offset = Offset(_viewer, _horizontal);
            var next = Math.Clamp(offset + step, 0, Limit(_viewer, _horizontal));
            var applied = next - offset;
            if (!_horizontal) WheelStep?.Invoke(applied);
            _viewer.SetCurrentValue(ScrollViewer.OffsetProperty, _horizontal
                ? new Vector(next, _viewer.Offset.Y)
                : new Vector(_viewer.Offset.X, next));
            if (!_motion.IsActive || Math.Abs(applied) < Math.Abs(step) - 0.01)
            {
                StopScrolling();
                return;
            }

            TopLevel.GetTopLevel(_viewer)?.RequestAnimationFrame(timestamp => Advance(timestamp, generation));
        }

        private static bool IsHorizontal(ScrollViewer viewer, PointerWheelEventArgs args)
        {
            return args.Delta.X != 0 || args.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
                   (!HasRange(viewer, false) && HasRange(viewer, true));
        }

        private static double Delta(PointerWheelEventArgs args, bool horizontal)
        {
            return horizontal && args.Delta.X != 0 ? args.Delta.X : args.Delta.Y;
        }

        private static double Offset(ScrollViewer viewer, bool horizontal)
        {
            return horizontal ? viewer.Offset.X : viewer.Offset.Y;
        }

        private static double Limit(ScrollViewer viewer, bool horizontal)
        {
            return Math.Max(0, horizontal
                ? viewer.Extent.Width - viewer.Viewport.Width
                : viewer.Extent.Height - viewer.Viewport.Height);
        }

        private static bool HasRange(ScrollViewer viewer, bool horizontal)
        {
            return (horizontal ? viewer.HorizontalScrollBarVisibility : viewer.VerticalScrollBarVisibility) !=
                   ScrollBarVisibility.Disabled &&
                   Limit(viewer, horizontal) > 0;
        }

        private static bool CanScroll(ScrollViewer viewer, double delta, bool horizontal)
        {
            return delta != 0 && HasRange(viewer, horizontal) &&
                   (delta > 0
                       ? Offset(viewer, horizontal) > 0
                       : Offset(viewer, horizontal) < Limit(viewer, horizontal));
        }
    }
}
