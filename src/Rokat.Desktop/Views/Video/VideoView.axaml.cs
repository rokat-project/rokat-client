using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Video;

namespace Rokat.Desktop.Views.Video;

/// <summary>Displays the inline selected stream, compact author choices and explicit local source picker.</summary>
public sealed partial class VideoView : UserControl
{
    private VideoViewModel? _model;
    private Grid? _home;
    private OverlayLayer? _layer;
    private Window? _window;
    private Control? _previousFocus;
    private IDisposable? _backgroundScope;
    private int _overlayRevision;
    private bool _publisherClosing;
    private string[] _visibleTracks = [];

    public VideoView()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) => UpdateVisibleTracks();
        this.ObserveAttachedDataContext<VideoViewModel>(ObserveModel);
        ViewerPanel.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !ViewerPanel.IsVisible) UpdateViewer();
        };
    }

    private void UpdateVisibleTracks()
    {
        var visible = _model is not null && StreamChoices.IsEffectivelyVisible && IsEffectivelyVisible
            ? StreamChoices.GetVisualDescendants().OfType<Button>()
                .Where(button => button is { DataContext: RemoteStreamTileViewModel { IsLocal: false }, IsEffectivelyVisible: true } && button.TransformToVisual(StreamChoices) is { } transform &&
                    new Rect(button.Bounds.Size).TransformToAABB(transform)
                        .Intersects(new Rect(StreamChoices.Bounds.Size)))
                .Select(button => ((RemoteStreamTileViewModel)button.DataContext!).TrackId).ToArray()
            : [];
        if (_visibleTracks.SequenceEqual(visible)) return;
        _visibleTracks = visible;
        _model?.SetVisibleThumbnailTracks(visible);
    }

    private void ObserveModel(VideoViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        StopObservingModel();
        _model?.SetVisibleThumbnailTracks([]);
        _visibleTracks = [];
        RemovePublisherOverlay();
        ViewerHost.Content = null;
        _model = model;
        if (model is null) return;
        model.PropertyChanged += OnModelChanged;
        _home ??= PublisherOverlay.Parent as Grid;
        UpdateViewer();
        var revision = _overlayRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision == _overlayRevision) UpdatePublisherOverlay();
        });
    }

    private void StopObservingModel()
    {
        if (_model is not { } model) return;
        model.PropertyChanged -= OnModelChanged;
        if (model.IsPublishPanelOpen) model.ClosePublishPanelCommand.Execute(null);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _model)) return;
        switch (args.PropertyName)
        {
            case nameof(VideoViewModel.IsPublishPanelOpen):
                UpdatePublisherOverlay();
                break;
            case nameof(VideoViewModel.IsViewerExpanded):
                UpdateViewer();
                break;
        }
    }

    private void UpdateViewer()
    {
        var expanded = _model?.IsViewerExpanded == true;
        if (expanded) ViewerHost.Content ??= new StreamViewer();
        else if (!ViewerPanel.IsVisible) ViewerHost.Content = null;
        if (ViewerHost.Content is StreamViewer viewer) viewer.SetPresentationActive(expanded);
    }

    private void UpdatePublisherOverlay()
    {
        if (_model is not { IsPublishPanelOpen: true } model)
        {
            if (_layer is not null && !_publisherClosing) _ = DismissPublisherOverlayAsync();
            return;
        }

        if (_layer is not null)
        {
            if (!_publisherClosing) return;

            _previousFocus = _window?.FocusManager.GetFocusedElement() as Control;
            _overlayRevision++;
            _publisherClosing = false;
            PublisherOverlay.IsHitTestVisible = PublisherOverlay.IsEnabled = true;
            _backgroundScope ??= ModalBackground.CoverWindow(PublisherOverlay);
            UiMotion.Reveal(PublisherOverlay, MotionEffect.Fade);
            UiMotion.Reveal(PublisherPanel, MotionEffect.Pop);
            PublisherOverlay.Focus();

            return;
        }

        _window = TopLevel.GetTopLevel(this) as Window;
        _layer = OverlayLayer.GetOverlayLayer(this);
        _home ??= PublisherOverlay.Parent as Grid;
        if (_window is null || _layer is null || _home is null)
        {
            _layer = null;
            return;
        }

        _previousFocus = _window.FocusManager.GetFocusedElement() as Control;
        PublisherHost.Content ??= new StreamPublisherView();
        _home.Children.Remove(PublisherOverlay);
        PublisherOverlay.IsVisible = true;
        PublisherOverlay.IsHitTestVisible = PublisherOverlay.IsEnabled = true;
        PublisherOverlay.DataContext = model;
        PublisherOverlay.Width = _window.ClientSize.Width;
        PublisherOverlay.Height = _window.ClientSize.Height;
        KeyboardNavigation.SetTabNavigation(PublisherOverlay, KeyboardNavigationMode.Cycle);
        _layer.Children.Add(PublisherOverlay);
        _backgroundScope = ModalBackground.CoverWindow(PublisherOverlay);
        _window.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, true);
        _window.PropertyChanged += OnWindowChanged;
        var revision = _overlayRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision == _overlayRevision && _layer is not null) PublisherOverlay.Focus();
        });
    }

    private async Task DismissPublisherOverlayAsync()
    {
        var revision = ++_overlayRevision;
        _publisherClosing = true;
        PublisherOverlay.IsHitTestVisible = PublisherOverlay.IsEnabled = false;
        _backgroundScope?.Dispose();
        _backgroundScope = null;
        RestorePublisherFocus();
        await Task.WhenAll(
            UiMotion.Animate(PublisherOverlay, PublisherOverlay.Opacity, PublisherOverlay.RenderTransform,
                0, UiMotion.Transform(), UiMotion.ExitDuration),
            UiMotion.Animate(PublisherPanel, PublisherPanel.Opacity, PublisherPanel.RenderTransform,
                0, UiMotion.Transform(.98, .98, y: 6), UiMotion.ExitDuration));
        if (revision == _overlayRevision && _model?.IsPublishPanelOpen != true) RemovePublisherOverlay();
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (!(_window is not null && _layer is not null && args.Property == TopLevel.ClientSizeProperty)) return;

        PublisherOverlay.Width = _window.ClientSize.Width;
        PublisherOverlay.Height = _window.ClientSize.Height;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (!(_layer is not null && _model?.IsPublishPanelOpen == true &&
              ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))) return;

        args.Handled = true;
        _model.ClosePublishPanelCommand.Execute(null);
    }

    private void OnPublisherBackdropPressed(object? sender, PointerPressedEventArgs args)
    {
        _model?.ClosePublishPanelCommand.Execute(null);
        args.Handled = true;
    }

    private void RemovePublisherOverlay()
    {
        _overlayRevision++;
        if (_layer is null) return;
        _publisherClosing = false;
        UiMotion.Stop(PublisherOverlay);
        UiMotion.Stop(PublisherPanel);
        _layer.Children.Remove(PublisherOverlay);
        PublisherOverlay.IsVisible = false;
        PublisherHost.Content = null;
        _backgroundScope?.Dispose();
        _backgroundScope = null;
        _layer = null;
        if (_window is not null)
        {
            _window.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
            _window.PropertyChanged -= OnWindowChanged;
        }

        _window = null;
        PublisherOverlay.Width = double.NaN;
        PublisherOverlay.Height = double.NaN;
        PublisherOverlay.ClearValue(DataContextProperty);
        if (_home is not null && PublisherOverlay.Parent is null) _home.Children.Add(PublisherOverlay);
        RestorePublisherFocus();
    }

    private void RestorePublisherFocus()
    {
        var focus = _previousFocus;
        _previousFocus = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }
}
