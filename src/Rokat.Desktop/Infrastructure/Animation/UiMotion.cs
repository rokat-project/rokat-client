using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Measurements;

namespace Rokat.Desktop.Infrastructure.Animation;

public enum MotionEffect
{
    None,
    Fade,
    Pop,
    Left,
    Right,
    Up
}

/// <summary>Shares short, interruptible presentation animations without delaying commands, focus or layout.</summary>
public sealed class UiMotion : AvaloniaObject
{
    public static readonly AttachedProperty<MotionEffect> EffectProperty =
        AvaloniaProperty.RegisterAttached<UiMotion, Control, MotionEffect>("Effect");

    public static readonly AttachedProperty<bool?> IsShownProperty =
        AvaloniaProperty.RegisterAttached<UiMotion, Control, bool?>("IsShown");

    public static readonly AttachedProperty<bool> SmoothProperty =
        AvaloniaProperty.RegisterAttached<UiMotion, Control, bool>("Smooth");

    public static readonly AttachedProperty<object?> ChangeKeyProperty =
        AvaloniaProperty.RegisterAttached<UiMotion, Control, object?>("ChangeKey");

    private static readonly ConditionalWeakTable<Control, MotionState> States = new();
    private static readonly HashSet<MotionState> Attached = [];
    private static readonly HashSet<MotionState> Running = [];
    public static bool IsEnabled { get; private set; } = true;
    public static event Action? AnimationSettingsChanged;
    public static TimeSpan EnterDuration => TimeSpan.FromMilliseconds(200);
    public static TimeSpan ExitDuration => TimeSpan.FromMilliseconds(160);

    private UiMotion()
    {
    }

    static UiMotion()
    {
        EffectProperty.Changed.AddClassHandler<Control>((control, _) => State(control));
        SmoothProperty.Changed.AddClassHandler<Control>((control, _) => State(control).ApplyTransitions());
        IsShownProperty.Changed.AddClassHandler<Control>((control, _) => State(control).Show());
        ChangeKeyProperty.Changed.AddClassHandler<Control>((control, _) =>
        {
            if (control.IsAttachedToVisualTree() && control.IsEffectivelyVisible) Reveal(control, MotionEffect.Fade);
        });
    }

    public static MotionEffect GetEffect(Control control)
    {
        return control.GetValue(EffectProperty);
    }

    public static void SetEffect(Control control, MotionEffect value)
    {
        control.SetValue(EffectProperty, value);
    }

    public static bool? GetIsShown(Control control)
    {
        return control.GetValue(IsShownProperty);
    }

    public static void SetIsShown(Control control, bool? value)
    {
        control.SetValue(IsShownProperty, value);
    }

    public static bool GetSmooth(Control control)
    {
        return control.GetValue(SmoothProperty);
    }

    public static void SetSmooth(Control control, bool value)
    {
        control.SetValue(SmoothProperty, value);
    }

    public static object? GetChangeKey(Control control)
    {
        return control.GetValue(ChangeKeyProperty);
    }

    public static void SetChangeKey(Control control, object? value)
    {
        control.SetValue(ChangeKeyProperty, value);
    }

    public static void SetRequested(bool enabled)
    {
        var wasEnabled = IsEnabled;
        IsEnabled = enabled;
        if (Application.Current is { } app)
        {
            app.Resources["RokatMotionFast"] = IsEnabled ? TimeSpan.FromMilliseconds(100) : TimeSpan.Zero;
            app.Resources["RokatMotionEnabled"] = IsEnabled;
        }

        if (wasEnabled == IsEnabled) return;
        AnimationSettingsChanged?.Invoke();
        if (!IsEnabled)
            foreach (var state in Running.ToArray())
                state.Cancel(true);
        foreach (var state in Attached.ToArray()) state.ApplyTransitions();
    }

    public static void Reveal(Control control, MotionEffect effect = MotionEffect.Up)
    {
        _ = RevealAsync(control, effect);
    }

    internal static Task RevealAsync(Control control, MotionEffect effect)
    {
        if (!IsEnabled || !control.IsAttachedToVisualTree() || !control.IsEffectivelyVisible)
        {
            State(control).Cancel(true);
            return Task.CompletedTask;
        }

        var state = State(control);
        // A second update during an entrance uses the current visual values, never a queue of entrances.
        var opacity = state.IsRunning ? control.Opacity : 0;
        var transform = state.IsRunning ? control.RenderTransform : Entrance(effect);
        return state.Start(opacity, transform, null, null, EnterDuration);
    }

    public static Task Animate(Control control, double? fromOpacity, ITransform? fromTransform,
        double? toOpacity, ITransform? toTransform, TimeSpan duration)
    {
        return State(control).Start(fromOpacity, fromTransform, toOpacity, toTransform, duration);
    }

    public static void Stop(Control control)
    {
        State(control).Cancel(false);
    }

    /// <summary>Holds the initial presentation until layout is ready, without exposing a full-size frame first.</summary>
    public static void Prepare(Control control, double opacity = 0)
    {
        State(control).Prepare(opacity);
    }

    public static TransformOperations Transform(double scaleX = 1, double scaleY = 1, double x = 0, double y = 0)
    {
        return FromMatrix(new Matrix(scaleX, 0, 0, scaleY, x, y));
    }

    private static TransformOperations FromMatrix(Matrix matrix)
    {
        var builder = TransformOperations.CreateBuilder(1);
        builder.AppendMatrix(matrix);
        return builder.Build();
    }

    private static TransformOperations Entrance(MotionEffect effect)
    {
        return effect switch
        {
            MotionEffect.Pop => Transform(.98, .98, y: 6),
            MotionEffect.Left => Transform(x: -12),
            MotionEffect.Right => Transform(x: 12),
            MotionEffect.Up => Transform(y: 6),
            _ => Transform()
        };
    }

    private static MotionState State(Control control)
    {
        return States.GetValue(control, static target => new MotionState(target));
    }

    private static TransformOperations Operations(ITransform? transform)
    {
        if (transform is TransformOperations operations) return operations;
        return transform is null ? TransformOperations.Identity : FromMatrix(transform.Value);
    }

    /// <summary>Drives one monotonic animation clock without letting keyframe cleanup reset the visible control.</summary>
    private sealed class AnimationProgress : Animatable
    {
        public static readonly StyledProperty<double> ValueProperty =
            AvaloniaProperty.Register<AnimationProgress, double>("Value");

        public AnimationProgress(Action<double> update)
        {
            PropertyChanged += (_, args) =>
            {
                if (args.Property == ValueProperty) update(GetValue(ValueProperty));
            };
        }
    }

    /// <summary>Owns one control's animation, cancels on detachment and settles visibility immediately when motion is disabled.</summary>
    private sealed class MotionState
    {
        private readonly Control _control;
        private CancellationTokenSource? _request;
        private Action? _complete;
        private bool _settingVisibility;
        private UiMotionInputBlock? _inputBlock;
        private IDisposable? _staticProgressTemplate;
        private bool _updatingProgress;
        private readonly Transitions? _originalTransitions;
        private Transitions? _motionTransitions;
        private IDisposable? _heldOpacity;
        private IDisposable? _heldTransform;
        private double _endOpacity;
        private ITransform? _endTransform;
        private bool _retainOpacity;
        private bool _retainTransform;
        private bool _prepared;
        public bool IsRunning => _request is not null || _prepared;

        public MotionState(Control control)
        {
            _control = control;
            _originalTransitions = control.Transitions;
            control.AttachedToVisualTree += OnAttached;
            control.DetachedFromVisualTree += OnDetached;
            control.PropertyChanged += OnPropertyChanged;
            if (!control.IsAttachedToVisualTree()) return;

            Attached.Add(this);
            UiPopupMotion.Observe(control);
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
        {
            Attached.Add(this);
            UiPopupMotion.Observe(_control);
            ApplyTransitions();
            if (GetIsShown(_control) is { } shown) SetVisibility(shown);
            if (_control.IsVisible && GetEffect(_control) is not MotionEffect.None)
                Reveal(_control, GetEffect(_control));
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
        {
            Attached.Remove(this);
            Cancel(false);
            RestoreProgress();
            _inputBlock?.Dispose();
            _inputBlock = null;
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Button.FlyoutProperty) UiPopupMotion.Observe(_control);
            if (args.Property == ProgressBar.IsIndeterminateProperty && !_updatingProgress && !IsEnabled)
                ApplyTransitions();
            if (args.Property != Visual.IsVisibleProperty || _settingVisibility) return;
            if (!_control.IsVisible)
            {
                Cancel(false);
                RestoreProgress();
            }
            else
            {
                ApplyTransitions();
                if (GetEffect(_control) is not MotionEffect.None) Reveal(_control, GetEffect(_control));
            }
        }

        public void Show()
        {
            if (GetIsShown(_control) is not { } shown) return;
            var wasVisible = _control.IsVisible;
            var opacity = _control.Opacity;
            var transform = _control.RenderTransform;
            var running = IsRunning;
            Cancel(false);
            // A closing overlay stops intercepting input immediately, while its visual fades out.
            if (shown)
            {
                _inputBlock?.Dispose();
                _inputBlock = null;
            }
            else
            {
                _inputBlock ??= new UiMotionInputBlock(_control);
            }

            if (!IsEnabled || !_control.IsAttachedToVisualTree() || (!wasVisible && !shown))
            {
                SetVisibility(shown);
                return;
            }

            SetVisibility(true);
            var effect = GetEffect(_control);
            _ = Start(shown && !wasVisible ? 0 : opacity,
                shown && !wasVisible && !running ? Entrance(effect) : transform,
                shown ? null : 0, shown ? null : Entrance(effect), shown ? EnterDuration : ExitDuration,
                () => SetVisibility(GetIsShown(_control) == true));
        }

        private void SetVisibility(bool visible)
        {
            _settingVisibility = true;
            _control.SetCurrentValue(Visual.IsVisibleProperty, visible);
            _settingVisibility = false;
        }

        public void ApplyTransitions()
        {
            if (!GetSmooth(_control))
            {
                if (_motionTransitions is not null && ReferenceEquals(_control.Transitions, _motionTransitions))
                    _control.Transitions = _originalTransitions;
                RestoreProgress();
                return;
            }

            if (!IsEnabled)
            {
                _control.Transitions = null;
                if (_control is not ProgressBar progress) return;

                if (!progress.IsIndeterminate)
                {
                    RestoreProgress();
                }
                else if (_staticProgressTemplate is null)
                {
                    // Keep the real indeterminate state and progress value.
                    var template = new FuncControlTemplate<ProgressBar>((_, scope) =>
                    {
                        var rail = new SegmentedTrack { IsHitTestVisible = false };
                        rail.Classes.Add("motionStaticTrack");
                        var indicator = new SegmentedTrack { Value = 100, IsHitTestVisible = false };
                        indicator.Classes.Add("motionStaticIndicator");
                        // Native range updates own this Border's width; keep the visible middle segment independent.
                        var nativeIndicator = new Border
                        { Name = "PART_Indicator", Height = 0, IsHitTestVisible = false };
                        scope.Register("PART_Indicator", nativeIndicator);
                        // A fixed middle section denotes an ongoing task, never a fabricated completion fraction.
                        var layout = new Grid
                        { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ClipToBounds = true };
                        Grid.SetColumnSpan(rail, 3);
                        Grid.SetColumnSpan(nativeIndicator, 3);
                        Grid.SetColumn(indicator, 1);
                        layout.Children.Add(nativeIndicator);
                        layout.Children.Add(rail);
                        layout.Children.Add(indicator);
                        return layout;
                    });
                    _staticProgressTemplate = progress.SetValue(TemplatedControl.TemplateProperty, template,
                        BindingPriority.Animation);
                }

                return;
            }

            RestoreProgress();
            if (_motionTransitions is not null)
            {
                if (!ReferenceEquals(_control.Transitions, _motionTransitions))
                    _control.Transitions = _motionTransitions;
                return;
            }

            var duration = TimeSpan.FromMilliseconds(100);
            var transitions = new Transitions();
            if (GetEffect(_control) == MotionEffect.None && GetIsShown(_control) is null)
                transitions.Add(new DoubleTransition { Property = Visual.OpacityProperty, Duration = duration });
            switch (_control)
            {
                case Border:
                    transitions.Add(new BrushTransition { Property = Border.BackgroundProperty, Duration = duration });
                    transitions.Add(new BrushTransition { Property = Border.BorderBrushProperty, Duration = duration });
                    transitions.Add(new CornerRadiusTransition
                    { Property = Border.CornerRadiusProperty, Duration = duration });
                    if (_control.Name == "ServerSelectionMarker")
                        transitions.Add(new DoubleTransition { Property = Layoutable.HeightProperty, Duration = duration });
                    break;
                case ContentPresenter:
                    transitions.Add(new BrushTransition
                    { Property = ContentPresenter.BackgroundProperty, Duration = duration });
                    transitions.Add(new BrushTransition
                    { Property = ContentPresenter.BorderBrushProperty, Duration = duration });
                    break;
                case ProgressBar:
                    transitions.Add(new DoubleTransition { Property = RangeBase.ValueProperty, Duration = duration });
                    break;
            }
            if (_originalTransitions is not null)
                foreach (var transition in _originalTransitions)
                    if (transition is not TransitionBase original ||
                        transitions.OfType<TransitionBase>().All(candidate => !(candidate.Property == original.Property)))
                        transitions.Add(transition);
            _motionTransitions = transitions;
            _control.Transitions = _motionTransitions;
        }

        private void RestoreProgress()
        {
            _updatingProgress = true;
            try
            {
                _staticProgressTemplate?.Dispose();
                _staticProgressTemplate = null;
            }
            finally
            {
                _updatingProgress = false;
            }
        }

        public Task Start(double? fromOpacity, ITransform? fromTransform, double? toOpacity,
            ITransform? toTransform, TimeSpan duration, Action? complete = null)
        {
            var startOpacity = fromOpacity ?? _control.Opacity;
            var startTransform = fromTransform ?? _control.RenderTransform ?? TransformOperations.Identity;
            Cancel(false);
            _endOpacity = toOpacity ?? _control.Opacity;
            _endTransform = toTransform ?? _control.RenderTransform ?? TransformOperations.Identity;
            _retainOpacity = toOpacity is not null;
            _retainTransform = toTransform is not null;
            if (!IsEnabled || !_control.IsAttachedToVisualTree())
            {
                SetDestination();
                complete?.Invoke();
                return Task.CompletedTask;
            }

            // Hold the first frame synchronously. The proxy clock also keeps its last frame during RunAsync cleanup.
            Hold(startOpacity, startTransform);
            var endOpacity = _endOpacity;
            var endTransform = Operations(_endTransform);
            var initialTransform = Operations(startTransform);
            var request = new CancellationTokenSource();
            _request = request;
            var lastProgress = -1d;
            var progress = new AnimationProgress(value =>
            {
                if (!ReferenceEquals(_request, request) || value < lastProgress) return;
                lastProgress = value;
                Hold(startOpacity + (endOpacity - startOpacity) * value,
                    TransformOperations.Interpolate(initialTransform, endTransform, value));
            });
            var animation = new Avalonia.Animation.Animation
            { Duration = duration, Easing = new CubicEaseOut(), FillMode = FillMode.None };
            var from = new KeyFrame { Cue = new Cue(0) };
            var to = new KeyFrame { Cue = new Cue(1) };
            from.Setters.Add(new Setter(AnimationProgress.ValueProperty, 0d));
            to.Setters.Add(new Setter(AnimationProgress.ValueProperty, 1d));
            animation.Children.Add(from);
            animation.Children.Add(to);
            _complete = complete;
            Running.Add(this);
            return Run(animation, progress, request);
        }

        private async Task Run(Avalonia.Animation.Animation animation, AnimationProgress progress, CancellationTokenSource request)
        {
            try
            {
                await animation.RunAsync(progress, request.Token);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(_request, request))
                {
                    _request = null;
                    Running.Remove(this);
                    SetDestination();
                    var complete = _complete;
                    _complete = null;
                    complete?.Invoke();
                }

                request.Dispose();
            }
        }

        public void Cancel(bool complete)
        {
            var wasRunning = IsRunning;
            var request = _request;
            _request = null;
            _prepared = false;
            Running.Remove(this);
            var completion = _complete;
            _complete = null;
            request?.Cancel();
            if (complete && wasRunning) SetDestination();
            else ClearHold();
            if (complete) completion?.Invoke();
        }

        public void Prepare(double opacity)
        {
            Cancel(false);
            if (!IsEnabled) return;
            _endOpacity = _control.Opacity;
            _endTransform = _control.RenderTransform ?? TransformOperations.Identity;
            _retainOpacity = _retainTransform = false;
            Hold(opacity, _endTransform);
            _prepared = true;
            Running.Add(this);
        }

        private void Hold(double opacity, ITransform? transform)
        {
            var oldOpacity = _heldOpacity;
            var oldTransform = _heldTransform;
            _heldOpacity = _control.SetValue(Visual.OpacityProperty, opacity, BindingPriority.Animation);
            _heldTransform = _control.SetValue(Visual.RenderTransformProperty, transform, BindingPriority.Animation);
            oldOpacity?.Dispose();
            oldTransform?.Dispose();
        }

        private void SetDestination()
        {
            Hold(_endOpacity, _endTransform);
            if (!_retainOpacity)
            {
                _heldOpacity?.Dispose();
                _heldOpacity = null;
            }

            if (_retainTransform) return;

            _heldTransform?.Dispose();
            _heldTransform = null;
        }

        private void ClearHold()
        {
            _heldOpacity?.Dispose();
            _heldOpacity = null;
            _heldTransform?.Dispose();
            _heldTransform = null;
        }
    }
}
