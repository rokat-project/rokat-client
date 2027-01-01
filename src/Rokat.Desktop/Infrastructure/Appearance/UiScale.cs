using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Enlarges layouts when space allows while preserving readable controls and responsive narrow layouts.</summary>
public sealed class UiScale : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<UiScale, Window, bool>("IsEnabled");

    public static readonly AttachedProperty<Size> ReferenceSizeProperty =
        AvaloniaProperty.RegisterAttached<UiScale, Window, Size>("ReferenceSize");

    private const double DefaultScale = 1.0;
    private static readonly ConditionalWeakTable<Window, WindowScaleState> States = new();
    private static readonly HashSet<WindowScaleState> OpenWindows = [];
    private static bool _automatic = true;

    static UiScale()
    {
        IsEnabledProperty.Changed.AddClassHandler<Window>((window, args) =>
        {
            if (args.NewValue is true)
                States.GetValue(window, static target => new WindowScaleState(target));
        });
    }

    private UiScale()
    {
    }

    public static bool GetIsEnabled(Window window)
    {
        return window.GetValue(IsEnabledProperty);
    }

    public static void SetIsEnabled(Window window, bool value)
    {
        window.SetValue(IsEnabledProperty, value);
    }

    public static Size GetReferenceSize(Window window)
    {
        return window.GetValue(ReferenceSizeProperty);
    }

    public static void SetReferenceSize(Window window, Size value)
    {
        window.SetValue(ReferenceSizeProperty, value);
    }

    public static void SetAutomatic(bool enabled)
    {
        if (_automatic == enabled) return;
        _automatic = enabled;
        foreach (var state in OpenWindows) state.Update();
    }

    /// <summary>Owns a window's layout transform and releases detached content when a viewer moves between windows.</summary>
    private sealed class WindowScaleState
    {
        private readonly Window _window;
        private readonly ScaleTransform _transform = new(DefaultScale, DefaultScale);
        private readonly LayoutTransformControl _host;
        private Size _referenceSize;
        private bool _wrapping;

        public WindowScaleState(Window window)
        {
            _window = window;
            _host = new LayoutTransformControl { LayoutTransform = _transform };
            window.Opened += OnOpened;
            window.Closed += OnClosed;
            window.SizeChanged += OnSizeChanged;
            window.PropertyChanged += OnPropertyChanged;
        }

        private void OnOpened(object? sender, EventArgs args)
        {
            // The shell uses its fixed design size even when the OS opens it smaller or maximized.
            // Other windows keep their own initial size; content-sized dimensions must not feed back into the scale.
            var reference = GetReferenceSize(_window);
            _referenceSize = double.IsFinite(reference.Width) && reference.Width > 0 &&
                             double.IsFinite(reference.Height) && reference.Height > 0
                ? reference
                : _window.ClientSize;
            OpenWindows.Add(this);
            WrapContent();
            Update();
        }

        private void OnClosed(object? sender, EventArgs args)
        {
            OpenWindows.Remove(this);
            _window.Opened -= OnOpened;
            _window.Closed -= OnClosed;
            _window.SizeChanged -= OnSizeChanged;
            _window.PropertyChanged -= OnPropertyChanged;
        }

        private void OnSizeChanged(object? sender, SizeChangedEventArgs args)
        {
            Update();
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property != ContentControl.ContentProperty || _wrapping || !OpenWindows.Contains(this)) return;
            // Clear the previous logical parent before another window or the embedded viewer reuses its control.
            _host.Child = null;
            WrapContent();
        }

        private void WrapContent()
        {
            if (_window.Content is not Control content || ReferenceEquals(content, _host)) return;
            _wrapping = true;
            try
            {
                _window.Content = null;
                _host.Child = content;
                _window.Content = _host;
            }
            finally
            {
                _wrapping = false;
            }
        }

        public void Update()
        {
            var factor = 1d;
            if (_automatic && _window.CanResize && _referenceSize is { Width: > 0, Height: > 0 })
            {
                var size = _window.ClientSize;
                var width = _window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight
                    ? double.PositiveInfinity
                    : size.Width / _referenceSize.Width;
                var height = _window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight
                    ? double.PositiveInfinity
                    : size.Height / _referenceSize.Height;
                var available = Math.Min(width, height);
                if (double.IsFinite(available) && available > 0) factor = available;
            }

            // A narrow desktop window reflows its panels instead of shrinking text and interaction targets.
            var scale = Math.Clamp(DefaultScale * factor, DefaultScale, 1.3);
            _transform.ScaleX = scale;
            _transform.ScaleY = scale;
        }
    }
}
