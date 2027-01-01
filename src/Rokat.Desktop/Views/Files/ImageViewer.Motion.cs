using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Views.Files;

/// <summary>Moves a retained image above the scroll viewport, then hands it to the stable viewer layout without a flash.</summary>
public partial class ImageViewer
{
    private bool _opening;
    private bool _flightStarted;
    private bool _openingQueued;
    private TaskCompletionSource? _openingCompletion;

    private void BeginOpeningMotion()
    {
        _openingCompletion = new TaskCompletionSource();
        _opening = UiMotion.IsEnabled;
        _flightStarted = false;
        _openingQueued = false;
        if (_opening && _previewLease is not null) UiMotion.Prepare(Backdrop);
        else UiMotion.Reveal(Backdrop, MotionEffect.Fade);
        UiMotion.Reveal(ViewerTopBar);
        UiMotion.Reveal(ViewerBottomBar);
        if (!_opening)
        {
            _openingCompletion.TrySetResult();
            return;
        }

        UiMotion.Prepare(ImageStage);
        ImageStage.LayoutUpdated += OnOpeningLayout;
    }

    private void OnOpeningLayout(object? sender, EventArgs args)
    {
        if (!_opening || _flightStarted || _closing || _openingQueued) return;
        _openingQueued = true;
        var revision = _revision;
        // UserControl children are attached lazily. Start only after the whole viewer has completed its first layout.
        Dispatcher.UIThread.Post(() =>
        {
            _openingQueued = false;
            if (revision == _revision) StartOpeningFlight();
        }, DispatcherPriority.Loaded);
    }

    private void StartOpeningFlight()
    {
        if (!_opening || _flightStarted || _closing) return;
        if (!UiMotion.IsEnabled)
        {
            FinishOpeningMotion();
            return;
        }

        var image = _previewLease?.Image ?? _bitmap;
        if (image is null || LayoutRect(ImageStage) is not { Width: > 1, Height: > 1 } target) return;
        PositionFlight(target, image);
        ImageTransitionLayer.UpdateLayout();
        if (!TransitionImage.IsAttachedToVisualTree()) return;
        _flightStarted = true;
        ImageStage.LayoutUpdated -= OnOpeningLayout;
        UiMotion.Reveal(Backdrop, MotionEffect.Fade);
        var from = OriginTransform(target) ?? UiMotion.Transform(.98, .98, y: 6);
        _ = OpenImageFlightAsync(from, _revision);
    }

    private async Task OpenImageFlightAsync(ITransform from, long revision)
    {
        await UiMotion.Animate(TransitionImage, 1, from, 1, UiMotion.Transform(), UiMotion.EnterDuration);
        if (revision == _revision && !_closing) FinishOpeningMotion();
    }

    private void FinishOpeningMotion()
    {
        if (!_opening) return;
        _opening = false;
        ImageStage.LayoutUpdated -= OnOpeningLayout;
        ClearFlight();
        if (PreviewImage.Source is null) UiMotion.Stop(FullImage);
        UiMotion.Stop(ImageStage);
        UiMotion.Stop(Backdrop);
        UpdateImageSize();
        _openingCompletion?.TrySetResult();
    }

    private Task DismissImageMotion(bool returnToOrigin)
    {
        _opening = false;
        ImageStage.LayoutUpdated -= OnOpeningLayout;
        _openingCompletion?.TrySetResult();
        if (!UiMotion.IsEnabled) return Task.CompletedTask;
        if (!TransitionImage.IsVisible)
        {
            var image = _bitmap ?? _previewLease?.Image;
            if (image is null || LayoutRect(ImageStage) is not { Width: > 1, Height: > 1 } target)
                return Task.CompletedTask;
            var transform = ImageStage.RenderTransform ?? UiMotion.Transform();
            PositionFlight(target, image);
            TransitionImage.SetCurrentValue(RenderTransformProperty, transform);
            UiMotion.Prepare(ImageStage);
        }

        var rect = LayoutRect(TransitionImage);
        var destination = returnToOrigin && rect is { } targetRect ? OriginTransform(targetRect) : null;
        return UiMotion.Animate(TransitionImage, TransitionImage.Opacity, TransitionImage.RenderTransform,
            0, destination ?? TransitionImage.RenderTransform, UiMotion.ExitDuration);
    }

    private void PositionFlight(Rect rect, IImage image)
    {
        TransitionImage.Width = rect.Width;
        TransitionImage.Height = rect.Height;
        Canvas.SetLeft(TransitionImage, rect.X);
        Canvas.SetTop(TransitionImage, rect.Y);
        TransitionImage.Source = image;
        TransitionImage.IsVisible = true;
    }

    private void ClearFlight()
    {
        TransitionImage.IsVisible = false;
        TransitionImage.Source = null;
        UiMotion.Stop(TransitionImage);
        TransitionImage.ClearValue(RenderTransformProperty);
    }

    private void ResetImageMotion()
    {
        _opening = false;
        _flightStarted = false;
        ImageStage.LayoutUpdated -= OnOpeningLayout;
        ClearFlight();
        _openingCompletion?.TrySetResult();
        _openingCompletion = null;
    }

    private Rect? LayoutRect(Control control)
    {
        // Exclude the control's own animated transform when finding its destination rectangle.
        if (control.GetVisualParent()?.TranslatePoint(control.Bounds.Position, this) is not { } point) return null;
        return new Rect(point, control.Bounds.Size);
    }

    private Rect? DisplayedImageRect()
    {
        Control image = TransitionImage.IsVisible ? TransitionImage : ImageStage;
        if (image.TranslatePoint(default, this) is not { } first ||
            image.TranslatePoint(new Point(image.Bounds.Width, image.Bounds.Height), this) is not { } last) return null;
        return new Rect(first, last);
    }

    private TransformOperations? OriginTransform(Rect destination)
    {
        if (_origin is not { } reference || !reference.TryGetTarget(out var origin) ||
            origin is not { IsEffectivelyVisible: true } ||
            !ReferenceEquals(TopLevel.GetTopLevel(origin), TopLevel.GetTopLevel(this)) ||
            origin.TranslatePoint(default, this) is not { } point || origin.Bounds.Width <= 0 ||
            origin.Bounds.Height <= 0) return null;
        var card = origin.GetVisualAncestors().OfType<Controls.Chat.AttachmentCard>().FirstOrDefault();
        var tile = origin.GetVisualAncestors().OfType<Controls.Files.FileCatalogTile>().FirstOrDefault();
        if ((card is not null && card.Attachment?.AttachmentId != _originAttachment) ||
            (tile is not null && tile.Item?.Image?.AttachmentId != _originAttachment)) return null;
        var source = new Rect(point, origin.Bounds.Size);
        return source.Intersects(new Rect(Bounds.Size)) ? MapRect(source, destination) : null;
    }

    private static TransformOperations MapRect(Rect source, Rect destination)
    {
        return UiMotion.Transform(
            source.Width / destination.Width, source.Height / destination.Height,
            source.Center.X - destination.Center.X, source.Center.Y - destination.Center.Y);
    }

    private void AnimateImageResize(Rect? before)
    {
        if (before is not { Width: > 0, Height: > 0 } from ||
            LayoutRect(ImageStage) is not { Width: > 0, Height: > 0 } to) return;
        _ = UiMotion.Animate(ImageStage, null, MapRect(from, to), null, UiMotion.Transform(),
            TimeSpan.FromMilliseconds(100));
    }
}
