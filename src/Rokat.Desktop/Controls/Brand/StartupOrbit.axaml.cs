using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Brand;

public enum StartupOrbitScene
{
    Welcome,
    Connection,
    Protection,
    Archive,
    WorkspaceWelcome,
    WorkspaceConnecting,
    ServerIdentity,
    ServerStructure,
    ServerAccess,
    Profile,
    NetworkRecovery,
}

/// <summary>Renders the shared Rokat illustration. A scene selects only the central sign and orbit tilt.</summary>
public sealed partial class StartupOrbit : UserControl
{
    public static readonly StyledProperty<StartupOrbitScene> SceneProperty =
        AvaloniaProperty.Register<StartupOrbit, StartupOrbitScene>(nameof(Scene));

    public static readonly StyledProperty<double> SignalAngleProperty =
        AvaloniaProperty.Register<StartupOrbit, double>(nameof(SignalAngle), -42);

    private readonly (Grid Track, TranslateTransform Offset, RotateTransform Trail, double Phase)[] _signals;
    private readonly TranslateTransform _coreShift = new();
    private readonly TranslateTransform _orbitShift = new();
    private TopLevel? _pointerHost;
    private Vector _pointerTarget;
    private long _lastParallaxFrame;
    private Control? _stageSymbol;
    private ImageViewportObserver? _viewport;
    private Rect? _moveOrigin;
    private int _stageRevision;
    private bool _enterOnShow;

    public StartupOrbit()
    {
        InitializeComponent();
        _signals =
        [
            (VioletOrbit, new TranslateTransform(), new RotateTransform(), -120),
            (BlueOrbit, new TranslateTransform(), new RotateTransform(), 0)
        ];
        VioletDot.RenderTransform = _signals[0].Offset;
        BlueDot.RenderTransform = _signals[1].Offset;
        VioletArc.RenderTransform = _signals[0].Trail;
        BlueArc.RenderTransform = _signals[1].Trail;
        CorePlane.RenderTransform = _coreShift;
        OrbitPlane.RenderTransform = _orbitShift;
        UpdateSignalPositions();
        OrbitPaths.Loaded += (_, _) => TryEnter();
    }

    public StartupOrbitScene Scene
    {
        get => GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    public double SignalAngle
    {
        get => GetValue(SignalAngleProperty);
        set => SetValue(SignalAngleProperty, value);
    }

    // Measure the drawing inside the Viewbox, excluding the empty space around it.
    private Rect? ArtworkBounds() =>
        _pointerHost is { } host && Artwork.TransformToVisual(host) is { } transform
            ? new Rect(Artwork.Bounds.Size).TransformToAABB(transform)
            : null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UiMotion.AnimationSettingsChanged += OnMotionSettingsChanged;
        _enterOnShow = UiMotion.IsEnabled;
        ShowStage(animate: false);
        if (UiMotion.IsEnabled) _viewport = new ImageViewportObserver(this, OnVisibilityChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _stageRevision++;
        StopMotion();
        UiMotion.AnimationSettingsChanged -= OnMotionSettingsChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SignalAngleProperty)
        {
            UpdateSignalPositions();
        }
        else if (change.Property == SceneProperty && this.IsAttachedToVisualTree())
        {
            var animate = !_enterOnShow && _pointerHost is not null && IsEffectivelyVisible;
            // Capture the current pose before the host rearranges the next step, even during a reversal.
            if (animate && _moveOrigin is null && ArtworkBounds() is { Width: > 0 } origin)
            {
                _moveOrigin = origin;
                LayoutUpdated += MoveAfterLayout;
            }
            ShowStage(animate);
        }
    }

    private void MoveAfterLayout(object? sender, EventArgs args)
    {
        var origin = _moveOrigin;
        StopLayoutMotion();
        if (!UiMotion.IsEnabled || !IsEffectivelyVisible || origin is not { } from ||
            ArtworkBounds() is not { Width: > 0 } to || from == to) return;

        var delta = from.Center - to.Center;
        var scale = from.Width / to.Width;
        _ = UiMotion.Animate(this, null, UiMotion.Transform(scale, scale, delta.X, delta.Y),
            null, null, TimeSpan.FromMilliseconds(440));
    }

    private void StopLayoutMotion()
    {
        LayoutUpdated -= MoveAfterLayout;
        _moveOrigin = null;
        UiMotion.Stop(this);
    }

    private void OnMotionSettingsChanged()
    {
        if (UiMotion.IsEnabled)
        {
            _viewport ??= new ImageViewportObserver(this, OnVisibilityChanged);
            return;
        }
        _enterOnShow = false;
        StopMotion();
        ShowStage(animate: false);
    }

    private void StopMotion()
    {
        _viewport?.Dispose();
        _viewport = null;
        SetOrbitMotion(false);
    }

    private void OnVisibilityChanged(bool visible)
    {
        SetOrbitMotion(visible);
        if (visible)
        {
            TryEnter();
            return;
        }

        // Resume the current stage after scrolling or restoring the window without replaying its entrance.
        if (!_enterOnShow) ShowStage(animate: false);
    }

    private void TryEnter()
    {
        if (!_enterOnShow || !OrbitPaths.IsLoaded || _pointerHost is null || !IsEffectivelyVisible) return;
        _enterOnShow = false;
        ShowStage(animate: true, entering: true);
    }

    private void SetOrbitMotion(bool active)
    {
        Classes.Set("orbitMotion", active);
        VioletTrail.IsVisible = BlueTrail.IsVisible = active;

        // The illustration itself must stay transparent to clicks and scrolling.
        if (active && _pointerHost is null && TopLevel.GetTopLevel(this) is { } host)
        {
            _pointerHost = host;
            host.AddHandler(PointerMovedEvent, TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
            host.PointerExited += ReleasePointer;
        }
        else if (!active && _pointerHost is { } previous)
        {
            StopLayoutMotion();
            previous.RemoveHandler(PointerMovedEvent, TrackPointer);
            previous.PointerExited -= ReleasePointer;
            _pointerHost = null;
            _pointerTarget = default;
            _lastParallaxFrame = 0;
            SetParallax(default);
        }
    }

    private void TrackPointer(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse || _pointerHost is not { } host) return;
        var size = host.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        var position = e.GetPosition(host);
        var direction = new Vector(2 * position.X / size.Width - 1, 2 * position.Y / size.Height - 1);
        _pointerTarget = direction * (4.5 / Math.Max(1, direction.Length));
    }

    private void ReleasePointer(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse) _pointerTarget = default;
    }

    private void UpdateParallax()
    {
        // Reuse the dots' animation clock. Keep easing consistent across display refresh rates.
        var current = new Vector(_coreShift.X, _coreShift.Y);
        var delta = _pointerTarget - current;
        if (delta == default)
        {
            _lastParallaxFrame = 0;
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var elapsed = _lastParallaxFrame == 0 ? 1d / 60 : Stopwatch.GetElapsedTime(_lastParallaxFrame, now).TotalSeconds;
        _lastParallaxFrame = now;
        var amount = 1 - Math.Exp(-Math.Min(elapsed, .04) / .12);
        SetParallax(delta.Length < .01 ? _pointerTarget : current + delta * amount);
    }

    private void SetParallax(Vector shift)
    {
        _coreShift.X = shift.X;
        _coreShift.Y = shift.Y;
        _orbitShift.X = -shift.X / 3;
        _orbitShift.Y = -shift.Y / 3;
    }

    private void ShowStage(bool animate, bool entering = false)
    {
        var (icon, angle) = Scene switch
        {
            StartupOrbitScene.Profile => (LucideIconKind.UserRoundPlus, -5),
            StartupOrbitScene.NetworkRecovery => (LucideIconKind.CloudDownload, -3),
            StartupOrbitScene.Archive => (LucideIconKind.FileArchive, -2),
            StartupOrbitScene.Connection => (LucideIconKind.Link2, 4),
            StartupOrbitScene.Protection => (LucideIconKind.LockKeyhole, -3),
            StartupOrbitScene.ServerIdentity => (LucideIconKind.Server, -4),
            StartupOrbitScene.ServerStructure => (LucideIconKind.PanelsTopLeft, 5),
            StartupOrbitScene.ServerAccess => (LucideIconKind.KeyRound, -3),
            StartupOrbitScene.WorkspaceConnecting => ((LucideIconKind?)null, 4),
            _ => ((LucideIconKind?)null, 0)
        };
        var revision = ++_stageRevision;
        var previous = _stageSymbol;
        var moving = animate && UiMotion.IsEnabled && OrbitPaths.IsLoaded && IsEffectivelyVisible;
        var glyph = previous == StageGlyph && moving && !entering ? AlternateGlyph : StageGlyph;
        Control symbol = icon.HasValue ? glyph : Mark;
        // A quick Back may reverse a fade that hasn't finished yet.
        var reversing = moving && !entering && symbol.IsVisible && (icon is null || glyph.Kind == icon);
        if (icon is { } kind) glyph.Kind = kind;
        _stageSymbol = symbol;
        var leaving = moving && !entering && previous != symbol ? previous : null;
        Mark.IsVisible = symbol == Mark || leaving == Mark;
        StageGlyph.IsVisible = symbol == StageGlyph || leaving == StageGlyph;
        AlternateGlyph.IsVisible = symbol == AlternateGlyph || leaving == AlternateGlyph;
        TurnTracks(angle, moving, entering);
        if (!moving)
        {
            UiMotion.Stop(OrbitPaths);
            UiMotion.Stop(StageGlow);
            UiMotion.Stop(Mark);
            UiMotion.Stop(StageGlyph);
            UiMotion.Stop(AlternateGlyph);
            StageGlow.Opacity = 0;
            symbol.RenderTransform = null;
            OrbitPaths.Opacity = symbol.Opacity = _enterOnShow ? 0 : 1;
            return;
        }

        if (entering)
            _ = UiMotion.Animate(OrbitPaths, 0, null, 1, null, TimeSpan.FromMilliseconds(440));
        if (leaving is not null) _ = FadeOutAsync(leaving, revision);
        _ = UiMotion.Animate(symbol, reversing ? null : 0, reversing ? null : UiMotion.Transform(.96, .96), 1, UiMotion.Transform(),
            TimeSpan.FromMilliseconds(320));
        if (!entering) _ = HighlightStageAsync(revision);
    }

    private async Task FadeOutAsync(Control outgoing, int revision)
    {
        await UiMotion.Animate(outgoing, null, null, 0, UiMotion.Transform(.90, .90), TimeSpan.FromMilliseconds(300));
        if (revision == _stageRevision) outgoing.IsVisible = false;
    }

    private async Task HighlightStageAsync(int revision)
    {
        await UiMotion.Animate(StageGlow, null, null, .58, null, TimeSpan.FromMilliseconds(160));
        if (revision == _stageRevision)
            await UiMotion.Animate(StageGlow, null, null, 0, null, TimeSpan.FromMilliseconds(320));
    }

    private void TurnTracks(double angle, bool animate, bool entering = false)
    {
        Turn(VioletOrbit, -15 + angle, 470);
        Turn(BlueOrbit, 14 + angle * .72, 400);
        Turn(PurpleOrbit, -31 + angle * 1.12, 500);

        void Turn(Grid track, double tilt, int duration)
        {
            var target = new RotateTransform(tilt);
            if (!animate)
            {
                UiMotion.Stop(track);
                track.RenderTransform = target;
                return;
            }

            var from = entering ? new RotateTransform(tilt - 5) : null;
            _ = UiMotion.Animate(track, null, from, null, target, TimeSpan.FromMilliseconds(duration));
        }
    }

    private void UpdateSignalPositions()
    {
        // Each marker and its ellipse share the track's rotated coordinate system.
        foreach (var (track, offset, trail, phase) in _signals)
        {
            var angle = SignalAngle + phase;
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            offset.X = track.Width * (1 + cos) / 2;
            offset.Y = track.Height * (1 + sin) / 2;
            trail.Angle = angle;
        }
        if (_pointerHost is not null) UpdateParallax();
    }
}
