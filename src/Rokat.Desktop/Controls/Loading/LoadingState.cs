using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Loading;

/// <summary>Adorns an empty loading region without replacing known content, bindings, focus or scroll position.</summary>
public sealed class LoadingState : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsLoadingProperty =
        AvaloniaProperty.RegisterAttached<LoadingState, Control, bool>("IsLoading");

    public static readonly AttachedProperty<bool> HasContentProperty =
        AvaloniaProperty.RegisterAttached<LoadingState, Control, bool>("HasContent");

    public static readonly AttachedProperty<LoadingSkeletonKind> KindProperty =
        AvaloniaProperty.RegisterAttached<LoadingState, Control, LoadingSkeletonKind>("Kind");

    private static readonly ConditionalWeakTable<Control, State> States = new();

    static LoadingState()
    {
        IsLoadingProperty.Changed.AddClassHandler<Control>((control, _) => GetState(control).Update());
        HasContentProperty.Changed.AddClassHandler<Control>((control, _) => GetState(control).Update());
        KindProperty.Changed.AddClassHandler<Control>((control, _) => GetState(control).Update());
    }

    public static bool GetIsLoading(Control control)
    {
        return control.GetValue(IsLoadingProperty);
    }

    public static void SetIsLoading(Control control, bool value)
    {
        control.SetValue(IsLoadingProperty, value);
    }

    public static bool GetHasContent(Control control)
    {
        return control.GetValue(HasContentProperty);
    }

    public static void SetHasContent(Control control, bool value)
    {
        control.SetValue(HasContentProperty, value);
    }

    public static LoadingSkeletonKind GetKind(Control control)
    {
        return control.GetValue(KindProperty);
    }

    public static void SetKind(Control control, LoadingSkeletonKind value)
    {
        control.SetValue(KindProperty, value);
    }

    private static State GetState(Control control)
    {
        return States.GetValue(control, static target => new State(target));
    }

    /// <summary>Owns the adorner and releases it on completion, ancestor hiding and detachment.</summary>
    private sealed class State
    {
        private readonly Control _target;
        private readonly LoadingSkeletonDelay _showDelay;
        private Border? _cover;
        private LoadingSkeleton? _skeleton;
        private AdornerLayer? _layer;
        private ImageViewportObserver? _viewport;
        private double? _originalMinimum;
        private bool _updating;
        private bool _inViewport;

        public State(Control target)
        {
            _target = target;
            _showDelay = new LoadingSkeletonDelay(Update);
            target.AttachedToVisualTree += (_, _) => Attach();
            target.DetachedFromVisualTree += (_, _) =>
            {
                _viewport?.Dispose();
                _viewport = null;
                _inViewport = false;
                Remove();
            };
            target.PropertyChanged += (_, change) =>
            {
                if (change.Property == StyledElement.DataContextProperty) _showDelay.Reset();
                if (change.Property == Visual.IsVisibleProperty || change.Property == ItemsControl.ItemCountProperty ||
                    change.Property == StyledElement.DataContextProperty)
                    Update();
            };
            if (TopLevel.GetTopLevel(target) is not null) Attach();
        }

        private void Attach()
        {
            Update();
        }

        public void Update()
        {
            if (_updating) return;
            _updating = true;
            try
            {
                if (!GetIsLoading(_target) || GetHasContent(_target) ||
                    _target is ItemsControl { ItemCount: > 0 } || TopLevel.GetTopLevel(_target) is null)
                {
                    _viewport?.Dispose();
                    _viewport = null;
                    _inViewport = false;
                    Remove();
                    return;
                }

                _viewport ??= new ImageViewportObserver(_target, visible =>
                {
                    _inViewport = visible;
                    Update();
                }, includeEmptyHeight: true);
                if (!_target.IsEffectivelyVisible || AdornerLayer.GetAdornerLayer(_target) is not { } layer)
                {
                    Remove();
                    return;
                }

                if (!_showDelay.Update(_inViewport, LoadingSkeletonDelay.DefaultDuration))
                {
                    _cover?.IsVisible = false;
                    return;
                }

                if (_target.MinHeight < 96 &&
                    GetKind(_target) is not (LoadingSkeletonKind.Image or LoadingSkeletonKind.Avatar) &&
                    _originalMinimum is null)
                {
                    _originalMinimum = _target.MinHeight;
                    _target.SetCurrentValue(Layoutable.MinHeightProperty, 96d);
                }

                if (_cover is null)
                {
                    _layer = layer;
                    _skeleton = new LoadingSkeleton { ShowDelay = TimeSpan.Zero };
                    _cover = new Border { Child = _skeleton, ClipToBounds = true, IsHitTestVisible = false };
                    _cover.Bind(Border.CornerRadiusProperty, _target.GetResourceObservable("ControlCornerRadius"));
                    _cover.Bind(Border.BackgroundProperty, _target.GetResourceObservable("RokatSurfaceBrush"));
                    AdornerLayer.SetAdornedElement(_cover, _target);
                    AdornerLayer.SetIsClipEnabled(_cover, true);
                    layer.Children.Add(_cover);
                }

                _skeleton!.Kind = GetKind(_target);
                _cover.IsVisible = true;
            }
            finally
            {
                _updating = false;
            }
        }

        private void Remove()
        {
            _showDelay.Reset();
            if (_cover is not null) _layer?.Children.Remove(_cover);
            _cover = null;
            _skeleton = null;
            _layer = null;
            if (_originalMinimum is not { } minimum) return;
            _originalMinimum = null;
            if (_target.MinHeight.Equals(96d)) _target.SetCurrentValue(Layoutable.MinHeightProperty, minimum);
        }
    }
}
