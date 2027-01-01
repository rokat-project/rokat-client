using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Controls.Profile;

/// <summary>Draws cropped profile media and streams GIF and WebP frames off-thread while visible.</summary>
public sealed partial class ProfileMediaView : Control, ICustomHitTest
{
    private static readonly StyledProperty<IBrush?> LoadingBrushProperty =
        AvaloniaProperty.Register<ProfileMediaView, IBrush?>("LoadingBrush");

    private static readonly StyledProperty<IBrush?> LoadingBackgroundProperty =
        AvaloniaProperty.Register<ProfileMediaView, IBrush?>("LoadingBackground");

    private static readonly StyledProperty<CornerRadius> LoadingCornerRadiusProperty =
        AvaloniaProperty.Register<ProfileMediaView, CornerRadius>("LoadingCornerRadius", new CornerRadius(4));

    public static readonly DirectProperty<ProfileMediaView, bool> ShowFallbackProperty =
        AvaloniaProperty.RegisterDirect<ProfileMediaView, bool>(nameof(ShowFallback), view => view.ShowFallback);

    /// <summary>Only empty or undecodable media should reveal the placeholder behind this view.</summary>
    public bool ShowFallback => _showFallback;

    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<ProfileMediaView, bool>(nameof(IsLoading));

    public bool IsLoading
    {
        get => GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<ProfileMediaView, Stretch>(nameof(Stretch), Stretch.UniformToFill);

    public static readonly StyledProperty<ProfileAvatarContent?> ContentProperty =
        AvaloniaProperty.Register<ProfileMediaView, ProfileAvatarContent?>(nameof(Content));

    public static readonly StyledProperty<IImage?> FallbackImageProperty =
        AvaloniaProperty.Register<ProfileMediaView, IImage?>(nameof(FallbackImage));

    public static readonly StyledProperty<ProfileCropDto?> CropProperty =
        AvaloniaProperty.Register<ProfileMediaView, ProfileCropDto?>(nameof(Crop));

    public static readonly StyledProperty<bool> AnimateProperty =
        AvaloniaProperty.Register<ProfileMediaView, bool>(nameof(Animate), true);

    public static readonly StyledProperty<bool> HoverOnlyProperty =
        AvaloniaProperty.Register<ProfileMediaView, bool>(nameof(HoverOnly));

    public static readonly StyledProperty<bool> ServerEmojiProperty =
        AvaloniaProperty.Register<ProfileMediaView, bool>(nameof(ServerEmoji));

    public static readonly StyledProperty<Rect?> CropViewportProperty =
        AvaloniaProperty.Register<ProfileMediaView, Rect?>(nameof(CropViewport));

    private CancellationTokenSource? _decode;
    private bool _decodeFailed;
    private bool _showFallback = true;
    private bool _attached;
    private bool _viewportVisible;
    private ImageViewportObserver? _playbackViewport;
    private ClientCache.ProfileImageLease? _imageLease;
    private IDisposable? _cacheRegistration;
    private IBrush? _loadingFill;
    private readonly LoadingSkeletonDelay _loadingDelay;

    public ProfileAvatarContent? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    public IImage? FallbackImage
    {
        get => GetValue(FallbackImageProperty);
        set => SetValue(FallbackImageProperty, value);
    }

    public ProfileCropDto? Crop
    {
        get => GetValue(CropProperty);
        set => SetValue(CropProperty, value);
    }

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public bool HoverOnly
    {
        get => GetValue(HoverOnlyProperty);
        set => SetValue(HoverOnlyProperty, value);
    }

    /// <summary>Applies the narrower server emoji decoding policy instead of profile media limits.</summary>
    public bool ServerEmoji
    {
        get => GetValue(ServerEmojiProperty);
        set => SetValue(ServerEmojiProperty, value);
    }

    public Rect? CropViewport
    {
        get => GetValue(CropViewportProperty);
        set => SetValue(CropViewportProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }


    public ProfileMediaView()
    {
        _animation = new GifAnimationController(this);
        _loadingDelay = new LoadingSkeletonDelay(UpdateLoading);
        ClipToBounds = true;
        LoadingState.SetKind(this, LoadingSkeletonKind.Image);
        Bind(LoadingBrushProperty, this.GetResourceObservable("RokatMutedBrush"));
        Bind(LoadingBackgroundProperty, this.GetResourceObservable("RokatSurfaceBrush"));
        Bind(LoadingCornerRadiusProperty, this.GetResourceObservable("ControlCornerRadius"));
        PointerEntered += (_, _) => UpdatePlayback();
        PointerExited += (_, _) => UpdatePlayback();
        _ = new ProfileVisibilityObserver(this, UpdatePlayback);
    }

    private bool ShouldAnimate => _attached && _viewportVisible && IsEffectivelyVisible && Animate &&
                                  ProfileMediaMotion.IsAllowed &&
                                  UiMotion.IsEnabled && (!HoverOnly || IsPointerOver);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ProfileMediaMotion.PreferenceChanged += UpdatePlayback;
        UiMotion.AnimationSettingsChanged += UpdatePlayback;
        _cacheRegistration =
            ClientCache.Shared.Register(async () => { await Dispatcher.UIThread.InvokeAsync(ReleaseFrames); },
                UpdatePlayback);
        _playbackViewport = new ImageViewportObserver(this, visible =>
        {
            _viewportVisible = visible;
            UpdatePlayback();
        });
        UpdatePlayback();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _playbackViewport?.Dispose();
        _playbackViewport = null;
        _viewportVisible = false;
        ProfileMediaMotion.PreferenceChanged -= UpdatePlayback;
        UiMotion.AnimationSettingsChanged -= UpdatePlayback;
        _cacheRegistration?.Dispose();
        _cacheRegistration = null;
        ReleaseFrames();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsLoadingProperty)
        {
            UpdateLoading();
            InvalidateVisual();
        }

        if (change.Property == LoadingBrushProperty)
            _loadingFill = LoadingSkeleton.CreateMediaFill(GetValue(LoadingBrushProperty));
        if (change.Property == LoadingBrushProperty || change.Property == LoadingBackgroundProperty ||
            change.Property == LoadingCornerRadiusProperty) InvalidateVisual();
        if (change.Property == ContentProperty || change.Property == ServerEmojiProperty)
        {
            if (change.Property == ContentProperty && change.GetOldValue<ProfileAvatarContent?>() is not null)
                _loadingDelay.Reset();
            ReleaseFrames();
            UpdatePlayback();
        }
        else if (change.Property == AnimateProperty || change.Property == HoverOnlyProperty ||
                 change.Property == IsVisibleProperty)
        {
            UpdatePlayback();
        }
        else if (change.Property == DataContextProperty)
        {
            _loadingDelay.Reset();
            UpdateLoading();
        }

        if (change.Property == FallbackImageProperty) UpdatePlayback();
        if (!(change.Property == CropProperty || change.Property == CropViewportProperty ||
            change.Property == StretchProperty || change.Property == BoundsProperty)) return;

        UpdateAnimationPresentation();
        InvalidateVisual();
    }

    private void UpdatePlayback()
    {
        UpdateLoading();
        if (!_attached || !IsEffectivelyVisible)
        {
            ReleaseFrames();
            return;
        }

        if (Content is null)
        {
            StopAnimation();
            InvalidateVisual();
            return;
        }

        if (ClientCache.Shared.IsClearing)
        {
            ReleaseFrames();
            return;
        }

        var animated = ShouldAnimate && Content.ContentType is "image/gif" or "image/webp";
        if (!animated) StopAnimation();
        if (!animated && FallbackImage is not null)
        {
            InvalidateVisual();
            return;
        }

        if (_imageLease is null && _decode is null) _ = DecodeAsync(Content);
        if (animated && _imageLease?.Animation is { } animation) StartAnimation(animation);
        InvalidateVisual();
    }

    private async Task DecodeAsync(ProfileAvatarContent content)
    {
        var owner = new CancellationTokenSource();
        _decode = owner;
        UpdateLoading();
        ClientCache.ProfileImageLease? lease = null;
        try
        {
            lease = await ClientCache.Shared.ReadProfileImageAsync(content, owner.Token, ServerEmoji);
            if (!_attached || !IsEffectivelyVisible || owner.IsCancellationRequested ||
                !ReferenceEquals(_decode, owner) || !ReferenceEquals(Content, content)) return;
            _decodeFailed = false;
            _imageLease = lease;
            lease = null;
            InvalidateVisual();
            if (ShouldAnimate && _imageLease.Animation is { } animation) StartAnimation(animation);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested || ClientCache.Shared.IsClearing)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (ReferenceEquals(_decode, owner) && !owner.IsCancellationRequested && _imageLease is null)
                _decodeFailed = true;
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_decode, owner)) _decode = null;
            UpdateLoading();
            owner.Dispose();
        }
    }

    private void ReleaseFrames()
    {
        _decode?.Cancel();
        _decode = null;
        _decodeFailed = false;
        UpdateLoading();
        StopAnimation();
        _imageLease?.Dispose();
        _imageLease = null;
        UpdateLoading();
        InvalidateVisual();
    }

    private bool HasPendingImage => FallbackImage is null && _imageLease is null && (IsLoading || _decode is not null);

    private void UpdateLoading()
    {
        SetAndRaise(ShowFallbackProperty, ref _showFallback,
            !IsLoading && FallbackImage is null && (Content is null || _decodeFailed));
        var show = _loadingDelay.Update(
            HasPendingImage && _attached && _viewportVisible && IsEffectivelyVisible,
            LoadingSkeletonDelay.DefaultDuration);
        LoadingSkeleton.Track(this, show);
        InvalidateVisual();
    }

    // Compositor frames must keep the same hover area as the static image.
    public bool HitTest(Point point)
    {
        return new Rect(Bounds.Size).Contains(point);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_animation.IsActive) return;
        var image = _imageLease?.Image ?? FallbackImage;
        if (image is null && HasPendingImage && _loadingDelay.HasElapsed)
        {
            var bounds = new Rect(Bounds.Size);
            var background = GetValue(LoadingBackgroundProperty);
            var avatar = LoadingState.GetKind(this) == LoadingSkeletonKind.Avatar;
            // The host clips the banner; mask its accent even outside the rounded highlight.
            if (!avatar) context.DrawRectangle(background, null, bounds);
            LoadingSkeleton.DrawMedia(context, bounds, background, _loadingFill,
                GetValue(LoadingCornerRadiusProperty), avatar);
        }

        if (image is null || Bounds.Width <= 0 || Bounds.Height <= 0 || image.Size.Width <= 0 ||
            image.Size.Height <= 0) return;
        var destination = ImageDestination(image.Size, Bounds.Size, CropViewport, Crop, Stretch);
        if (destination is { Width: > 0, Height: > 0 })
            context.DrawImage(image, new Rect(image.Size), destination);
    }

    private static Rect ImageDestination(Size imageSize, Size size, Rect? cropViewport, ProfileCropDto? framing,
        Stretch stretch)
    {
        var viewport = cropViewport ?? new Rect(size);
        if (viewport.Width <= 0 || viewport.Height <= 0 || imageSize.Width <= 0 || imageSize.Height <= 0)
            return default;
        if (stretch != Stretch.UniformToFill)
        {
            var scaleX = viewport.Width / imageSize.Width;
            var scaleY = viewport.Height / imageSize.Height;
            (scaleX, scaleY) = stretch switch
            {
                Stretch.Uniform => (Math.Min(scaleX, scaleY), Math.Min(scaleX, scaleY)),
                Stretch.None => (1, 1),
                _ => (scaleX, scaleY)
            };
            var fitWidth = imageSize.Width * scaleX;
            var fitHeight = imageSize.Height * scaleY;
            return new Rect(viewport.X + (viewport.Width - fitWidth) / 2,
                viewport.Y + (viewport.Height - fitHeight) / 2, fitWidth, fitHeight);
        }

        var crop = framing.OrDefaultCrop();
        var fill = Math.Max(viewport.Width / imageSize.Width, viewport.Height / imageSize.Height) *
                   Math.Clamp(crop.Scale, 1, 8);
        var width = imageSize.Width * fill;
        var height = imageSize.Height * fill;
        return new Rect(viewport.X - (width - viewport.Width) * Math.Clamp(crop.X, 0, 1),
            viewport.Y - (height - viewport.Height) * Math.Clamp(crop.Y, 0, 1), width, height);
    }
}
