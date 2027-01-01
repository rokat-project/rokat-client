using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Renders and pauses a notification deadline while its card or desktop window is in use.</summary>
internal sealed class StatusCountdown : IDisposable
{
    private readonly Control _host;
    private readonly Border _bar;
    private readonly ScaleTransform _scale = new();
    private readonly StatusLifetime _clock;
    private bool _holding;

    public StatusCountdown(Control host, Border bar, StatusLifetime clock)
    {
        _host = host;
        _bar = bar;
        _clock = clock;
        _bar.RenderTransform = _scale;
        _host.PropertyChanged += OnHostChanged;
        _clock.Changed += UpdateBar;
        UiMotion.AnimationSettingsChanged += UpdateBar;
        UpdatePause();
        UpdateBar();
    }

    private void OnHostChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == InputElement.IsPointerOverProperty || args.Property == InputElement.IsKeyboardFocusWithinProperty ||
            args.Property == Visual.IsVisibleProperty)
            UpdatePause();
    }

    private void UpdatePause()
    {
        var hold = _host.IsEffectivelyVisible && (_host.IsPointerOver || _host.IsKeyboardFocusWithin);
        if (_holding == hold) return;
        _holding = hold;
        if (hold) _clock.Pause();
        else _clock.Resume();
    }

    private void UpdateBar()
    {
        _scale.Transitions = null;
        _bar.IsVisible = !_clock.IsDismissed && UiMotion.IsEnabled;
        if (!_bar.IsVisible) return;
        var remaining = _clock.Remaining;
        _scale.ScaleX = Math.Clamp(remaining / _clock.Duration, 0, 1);
        if (_clock.IsPaused || remaining <= TimeSpan.Zero) return;
        _scale.Transitions =
        [
            new DoubleTransition
            {
                Property = ScaleTransform.ScaleXProperty,
                Duration = remaining,
                Easing = new LinearEasing()
            }
        ];
        _scale.ScaleX = 0;
    }

    public void Dispose()
    {
        UiMotion.AnimationSettingsChanged -= UpdateBar;
        _host.PropertyChanged -= OnHostChanged;
        _clock.Changed -= UpdateBar;
        _scale.Transitions = null;
        if (_holding) _clock.Resume();
        _holding = false;
    }
}
