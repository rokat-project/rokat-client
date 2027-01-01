using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Shell;

/// <summary>Slides the existing panel through a clipped viewport without rebuilding its contents or moving chat on hover.</summary>
public sealed class PanelRevealHost : Border
{
    public const double CollapsedWidth = 12;
    public const double ChannelPeekWidth = 32;
    private double PeekWidth => RevealFromRight ? 60 : ChannelPeekWidth;

    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<PanelRevealHost, bool>(nameof(IsExpanded));

    public static readonly StyledProperty<bool> RevealFromRightProperty =
        AvaloniaProperty.Register<PanelRevealHost, bool>(nameof(RevealFromRight));

    public static readonly RoutedEvent<RoutedEventArgs> OpenRequestedEvent =
        RoutedEvent.Register<PanelRevealHost, RoutedEventArgs>(nameof(OpenRequested), RoutingStrategies.Bubble);

    private double _panelWidth = 238;
    private double? _layoutWidth;
    private Transitions? _hoverTransitions;
    private Control? _focusAfterLayout;
    private NavigationMethod _focusAfterLayoutNavigation;
    private bool _keyboardFocus;
    private bool _pressed;
    private bool _spacePressed;
    private Control? _focusBeforeCollapse;

    internal NavigationMethod OpenNavigationMethod { get; private set; }
    internal bool IsPeeking { get; private set; }
    internal event Action? PeekChanged;
    public IRelayCommand ExpandCommand { get; }

    public PanelRevealHost()
    {
        ExpandCommand = new RelayCommand(() => RequestOpen(NavigationMethod.Tab));
        ClipToBounds = true;
        Background = Brushes.Transparent;
        Width = CollapsedWidth;
        Focusable = true;
        FocusAdorner = new FuncTemplate<Control>(() =>
        {
            var outline = new Border { BorderThickness = new Thickness(2), IsHitTestVisible = false };
            outline.Bind(BorderBrushProperty, this.GetResourceObservable("RokatFocusBrush"));
            outline.Bind(CornerRadiusProperty, this.GetResourceObservable("ControlCornerRadius"));
            return outline;
        });
        PointerEntered += (_, _) =>
        {
            if (!IsExpanded) SetPeek(true);
        };
        PointerExited += (_, _) => { SetPeek(_keyboardFocus); };
        PointerPressed += (_, args) =>
        {
            if (IsExpanded || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _pressed = true;
            args.Pointer.Capture(this);
            args.Handled = true;
        };
        PointerReleased += (_, args) =>
        {
            if (!_pressed) return;
            _pressed = false;
            args.Pointer.Capture(null);
            args.Handled = true;
            if (!IsExpanded && new Rect(Bounds.Size).Contains(args.GetPosition(this))) RequestOpen();
        };
        PointerCaptureLost += (_, _) => _pressed = false;
        GotFocus += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, this)) return;
            if (!(!IsExpanded && args.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)) return;

            _keyboardFocus = true;
            SetPeek(true);
        };
        LostFocus += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, this)) return;
            _spacePressed = false;
            _keyboardFocus = false;
            if (!IsPointerOver) SetPeek(false);
        };
        KeyDown += (_, args) =>
        {
            if (IsExpanded || args.Key is not (Key.Enter or Key.Space)) return;
            args.Handled = true;
            if (args.Key == Key.Space)
            {
                _spacePressed = true;
                return;
            }

            RequestOpen(NavigationMethod.Tab);
        };
        KeyUp += (_, args) =>
        {
            if (!_spacePressed || args.Key != Key.Space) return;
            _spacePressed = false;
            args.Handled = true;
            if (!IsExpanded) RequestOpen(NavigationMethod.Tab);
        };
        AttachedToVisualTree += (_, _) => UiMotion.AnimationSettingsChanged += OnAnimationSettingsChanged;
        DetachedFromVisualTree += (_, _) =>
        {
            UiMotion.AnimationSettingsChanged -= OnAnimationSettingsChanged;
            ResetPeek();
        };
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public bool RevealFromRight
    {
        get => GetValue(RevealFromRightProperty);
        set => SetValue(RevealFromRightProperty, value);
    }

    public event EventHandler<RoutedEventArgs> OpenRequested
    {
        add => AddHandler(OpenRequestedEvent, value);
        remove => RemoveHandler(OpenRequestedEvent, value);
    }

    internal void Configure(bool expanded, double panelWidth)
    {
        if (Math.Abs(_panelWidth - panelWidth) > .1)
        {
            _panelWidth = panelWidth;
            InvalidateMeasure();
        }

        IsExpanded = expanded;
        ApplyState();
    }

    internal void ResetPeek()
    {
        _keyboardFocus = false;
        SetPeek(false);
    }

    internal double RevealWidth =>
        IsExpanded ? _panelWidth : IsPeeking ? Math.Min(PeekWidth, _panelWidth * .5) : CollapsedWidth;

    internal void BeginLayout()
    {
        if (_layoutWidth.HasValue) return;
        _layoutWidth = Width;
        _hoverTransitions = Transitions;
        SetCurrentValue(TransitionsProperty, null);
        ApplyState();
    }

    internal void SetLayoutWidth(double width)
    {
        _layoutWidth = width;
        ApplyState();
    }

    internal void EndLayout()
    {
        if (!_layoutWidth.HasValue) return;
        _layoutWidth = null;
        SetCurrentValue(TransitionsProperty, _hoverTransitions);
        _hoverTransitions = null;
        ApplyState();
        if (IsExpanded && _focusAfterLayout is { Focusable: true, IsEffectivelyVisible: true } focus)
            focus.Focus(_focusAfterLayoutNavigation);
        _focusAfterLayout = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExpandedProperty || change.Property == ChildProperty)
        {
            var restoreFocus = change.Property == IsExpandedProperty && !IsExpanded &&
                               Child?.IsKeyboardFocusWithin == true;
            var expandedFocus = change.Property == IsExpandedProperty && IsExpanded && IsFocused
                ? _focusBeforeCollapse
                : null;
            var navigation = _keyboardFocus ? NavigationMethod.Tab : NavigationMethod.Unspecified;
            if (restoreFocus)
                _focusBeforeCollapse = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() as Control;
            var collapsedNavigation = _focusBeforeCollapse?.Classes.Contains(":focus-visible") == true
                ? NavigationMethod.Tab
                : NavigationMethod.Unspecified;
            if (change.Property == ChildProperty) _focusBeforeCollapse = null;
            ApplyState();
            if (restoreFocus)
            {
                Focus(collapsedNavigation);
            }
            else if (expandedFocus is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
            {
                if (_layoutWidth.HasValue)
                {
                    _focusAfterLayout = expandedFocus;
                    _focusAfterLayoutNavigation = navigation;
                }
                else
                {
                    expandedFocus.Focus(navigation);
                }
            }
        }

        if (change.Property == RevealFromRightProperty) InvalidateArrange();
        if (change.Property == IsVisibleProperty && !IsVisible) ResetPeek();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(new Size(_panelWidth, availableSize.Height));
        return new Size(Width, Child?.DesiredSize.Height ?? 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(RevealFromRight ? 0 : finalSize.Width - _panelWidth, 0,
            _panelWidth, finalSize.Height));
        return finalSize;
    }

    private void SetPeek(bool peek)
    {
        if (IsPeeking == peek) return;
        IsPeeking = peek;
        ApplyState();
        PeekChanged?.Invoke();
    }

    private void ApplyState()
    {
        Focusable = !IsExpanded;
        Cursor = IsExpanded ? null : new Cursor(StandardCursorType.Hand);
        if (Child is { } child)
        {
            child.IsHitTestVisible = IsExpanded && !_layoutWidth.HasValue;
            KeyboardNavigation.SetTabNavigation(child,
                IsExpanded && !_layoutWidth.HasValue ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
        }

        Width = _layoutWidth ?? RevealWidth;
    }

    private void OnAnimationSettingsChanged()
    {
        if (UiMotion.IsEnabled) return;
        // Removing transitions completes an in-flight width animation at its current target immediately.
        var transitions = Transitions;
        SetCurrentValue(TransitionsProperty, null);
        ApplyState();
        SetCurrentValue(TransitionsProperty, transitions);
    }

    private void RequestOpen(NavigationMethod navigationMethod = NavigationMethod.Unspecified)
    {
        OpenNavigationMethod = navigationMethod;
        // Explicit opening lets the shell select the destination and preserve keyboard focus visuals.
        _focusBeforeCollapse = null;
        ResetPeek();
        RaiseEvent(new RoutedEventArgs(OpenRequestedEvent));
    }
}
