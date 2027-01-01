using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Animates the selected viewer above chat and preserves its user-resized share of the central workspace.</summary>
public sealed partial class MainWindow
{
    private const double SplitterHeight = 8;
    private const double MinimumViewerHeight = 140;
    // Keep room for the channel header, a few messages and the focused editor.
    private const double MinimumConversationHeight = 440;

    private double MaximumViewerHeight => Math.Max(MinimumViewerHeight,
        ContentWorkspace.Bounds.Height - SplitterHeight - MinimumConversationHeight);

    private static readonly StyledProperty<double> InlineMediaHeightProperty =
        AvaloniaProperty.Register<MainWindow, double>("InlineMediaHeight");

    private readonly DoubleTransition _inlineMediaTransition = new()
    {
        Property = InlineMediaHeightProperty,
        Easing = new CubicEaseOut()
    };

    private Control? _inlineMediaPreviousFocus;
    private double _inlineMediaFraction = .48;
    private double _inlineCallMediaFraction = .36;
    private double _inlineMediaTarget = -1;
    private bool _inlineMediaExpanded;
    private bool _inlineMediaFullscreen;
    private bool _applyingInlineMedia;
    private bool _inlineMediaAnimating;

    private void InitializeInlineMedia()
    {
        ContentWorkspace.SizeChanged += (_, _) => UpdateWorkspaceMediaBounds();
        ContentWorkspace.RowDefinitions[0].PropertyChanged += (_, args) =>
        {
            if (args.Property != RowDefinition.HeightProperty || _applyingInlineMedia || _inlineMediaAnimating ||
                !_inlineMediaExpanded || _inlineMediaFullscreen || ContentWorkspace.Bounds.Height <= 0) return;
            var height = ContentWorkspace.RowDefinitions[0].Height;
            if (!height.IsAbsolute) return;

            var fraction = Math.Clamp(height.Value / ContentWorkspace.Bounds.Height, .15, .85);
            if (_videoModel?.IsViewingCallScreen == true) _inlineCallMediaFraction = fraction;
            else _inlineMediaFraction = fraction;
        };
        UiMotion.AnimationSettingsChanged += OnInlineMediaAnimationSettingsChanged;
        Closed += (_, _) =>
        {
            UiMotion.AnimationSettingsChanged -= OnInlineMediaAnimationSettingsChanged;
            Transitions?.Remove(_inlineMediaTransition);
        };
    }

    private void UpdateWorkspaceMediaBounds()
    {
        var expanded = _videoModel?.IsViewerExpanded == true;
        var fullscreen = expanded && _videoModel?.IsViewerFullscreen == true;
        var total = ContentWorkspace.Bounds.Height;
        if (total <= 0) return;
        var maximum = MaximumViewerHeight;
        var fraction = _videoModel?.IsViewingCallScreen == true ? _inlineCallMediaFraction : _inlineMediaFraction;
        var target = !expanded ? 0 :
            fullscreen ? total :
            Math.Clamp(total * fraction, MinimumViewerHeight, maximum);
        var stateChanged = expanded != _inlineMediaExpanded || fullscreen != _inlineMediaFullscreen;
        var wasFullscreen = _inlineMediaFullscreen;
        _inlineMediaExpanded = expanded;
        _inlineMediaFullscreen = fullscreen;
        if (fullscreen && !wasFullscreen && ContentWorkspace.IsEffectivelyVisible)
        {
            _inlineMediaPreviousFocus = FocusManager.GetFocusedElement() as Control;
            MediaPanel.Focus();
        }

        if (Math.Abs(target - _inlineMediaTarget) < .1 && !stateChanged &&
            (!expanded || fullscreen || _inlineMediaAnimating ||
             Math.Abs(ContentWorkspace.RowDefinitions[0].MaxHeight - maximum) < .1))
            return;

        _inlineMediaTarget = target;
        // Freeze an interrupted transition at its currently rendered height before changing the destination.
        var current = ContentWorkspace.RowDefinitions[0].ActualHeight;
        Transitions?.Remove(_inlineMediaTransition);
        SetValue(InlineMediaHeightProperty, current);
        _inlineMediaAnimating = stateChanged && IsVisible && UiMotion.IsEnabled;
        UiMotion.SetIsShown(MediaPanel, expanded);
        ConversationPanel.IsVisible = !fullscreen;
        if (wasFullscreen && !fullscreen && _inlineMediaPreviousFocus is { } previousFocus)
        {
            _inlineMediaPreviousFocus = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_inlineMediaFullscreen && previousFocus.IsEffectivelyVisible) previousFocus.Focus();
            });
        }

        MediaSplitter.IsVisible = expanded && !fullscreen;
        MediaSplitter.IsEnabled = expanded && !fullscreen && !_inlineMediaAnimating && maximum > MinimumViewerHeight;
        _applyingInlineMedia = true;
        try
        {
            ContentWorkspace.RowDefinitions[0].MinHeight = 0;
            ContentWorkspace.RowDefinitions[0].MaxHeight = double.PositiveInfinity;
            ContentWorkspace.RowDefinitions[1].Height = new GridLength(expanded && !fullscreen ? SplitterHeight : 0);
            ContentWorkspace.RowDefinitions[2].Height =
                fullscreen ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        }
        finally
        {
            _applyingInlineMedia = false;
        }

        if (_inlineMediaAnimating)
        {
            _inlineMediaTransition.Duration = target >= current ? UiMotion.EnterDuration : UiMotion.ExitDuration;
            Transitions ??= [];
            Transitions.Add(_inlineMediaTransition);
        }

        SetValue(InlineMediaHeightProperty, target);
        if (!_inlineMediaAnimating) ApplyInlineMediaHeight(target);
    }

    private void ApplyInlineMediaHeight(double height)
    {
        _applyingInlineMedia = true;
        try
        {
            var row = ContentWorkspace.RowDefinitions[0];
            row.Height = new GridLength(Math.Max(0, height));
            if (Math.Abs(height - _inlineMediaTarget) >= .1) return;
            _inlineMediaAnimating = false;
            row.MinHeight = _inlineMediaExpanded && !_inlineMediaFullscreen ? MinimumViewerHeight : 0;
            row.MaxHeight = _inlineMediaExpanded ? _inlineMediaFullscreen ? double.PositiveInfinity : MaximumViewerHeight : 0;
            MediaSplitter.IsEnabled = _inlineMediaExpanded && !_inlineMediaFullscreen && row.MaxHeight > row.MinHeight;
        }
        finally
        {
            _applyingInlineMedia = false;
        }
    }

    private void OnInlineMediaAnimationSettingsChanged()
    {
        if (UiMotion.IsEnabled || !_inlineMediaAnimating) return;
        Transitions?.Remove(_inlineMediaTransition);
        SetValue(InlineMediaHeightProperty, _inlineMediaTarget);
        ApplyInlineMediaHeight(_inlineMediaTarget);
    }
}
