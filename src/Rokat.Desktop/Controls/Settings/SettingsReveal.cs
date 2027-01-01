using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Settings;

/// <summary>Reveals dependent settings with interruptible height and opacity motion, including their leading gap.</summary>
public sealed class SettingsReveal : Decorator
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<SettingsReveal, bool>(nameof(IsExpanded));

    public static readonly StyledProperty<double> GapProperty =
        AvaloniaProperty.Register<SettingsReveal, double>(nameof(Gap));

    private static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<SettingsReveal, double>("Progress");

    private readonly DoubleTransition _progressTransition = new()
    {
        Property = ProgressProperty,
        Easing = new CubicEaseOut()
    };

    private UiMotionInputBlock? _inputBlock;

    static SettingsReveal()
    {
        AffectsMeasure<SettingsReveal>(ProgressProperty, GapProperty);
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public SettingsReveal()
    {
        ClipToBounds = true;
        Opacity = 0;
        IsVisible = false;
        AttachedToVisualTree += (_, _) =>
        {
            UiMotion.AnimationSettingsChanged += OnAnimationSettingsChanged;
            SetExpanded(false);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            UiMotion.AnimationSettingsChanged -= OnAnimationSettingsChanged;
            SetExpanded(false);
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExpandedProperty)
        {
            SetExpanded(UiMotion.IsEnabled && this.IsAttachedToVisualTree());
        }
        else if (change.Property == ProgressProperty)
        {
            var progress = Math.Clamp(GetValue(ProgressProperty), 0, 1);
            Opacity = progress;
            IsVisible = IsExpanded || progress > 0;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;
        child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return new Size(child.DesiredSize.Width,
            (child.DesiredSize.Height + Gap) * Math.Clamp(GetValue(ProgressProperty), 0, 1));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
            child.Arrange(new Rect(0, Gap, finalSize.Width, child.DesiredSize.Height));
        return finalSize;
    }

    private void OnAnimationSettingsChanged()
    {
        SetExpanded(false);
    }

    private void SetExpanded(bool animate)
    {
        // Closing content stops accepting input while retaining its normal colors through the fade.
        if (IsExpanded || !this.IsAttachedToVisualTree())
        {
            _inputBlock?.Dispose();
            _inputBlock = null;
        }
        else
        {
            _inputBlock ??= new UiMotionInputBlock(this);
        }

        if (IsExpanded) IsVisible = true;
        if (animate)
        {
            _progressTransition.Duration = IsExpanded ? UiMotion.EnterDuration : UiMotion.ExitDuration;
            Transitions ??= [_progressTransition];
        }
        else
        {
            Transitions = null;
        }

        // Persist the destination below the transition's temporary animation value.
        // SetCurrentValue can be cleared when that animation value is released.
        SetValue(ProgressProperty, IsExpanded ? 1d : 0d);
        if (animate) return;

        Opacity = IsExpanded ? 1 : 0;
        IsVisible = IsExpanded;
    }
}
