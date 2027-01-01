using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;
using Rokat.Desktop.Controls.Shell;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Moves panel viewports, reserved columns and splitters with one interruptible layout animation.</summary>
public sealed partial class MainWindow
{
    private static readonly StyledProperty<double> WorkspaceProgressProperty =
        AvaloniaProperty.Register<MainWindow, double>("WorkspaceProgress");

    private static readonly int[] WorkspaceMotionColumns = [0, 4, 1, 3];

    private readonly DoubleTransition _workspaceTransition = new()
    {
        Property = WorkspaceProgressProperty,
        Easing = new CubicEaseOut()
    };

    private double[] _workspaceStart = [];
    private double[] _workspaceTarget = [];
    private double[] _workspaceApplied = [];
    private double[] _workspaceViewportStart = [];
    private double[] _workspaceViewportTarget = [];
    private PanelRevealHost[] _workspaceHosts = [];
    private bool _workspaceAnimating;
    private bool _ignoreWorkspaceProgress;
    private bool _workspaceChannelsExpanded;
    private bool _workspaceMembersExpanded;
    private double _workspacePanelBudget;

    static MainWindow()
    {
        WorkspaceProgressProperty.Changed.AddClassHandler<MainWindow>((window, _) =>
        {
            if (!window._ignoreWorkspaceProgress)
                window.ApplyWorkspaceFrame(window.GetValue(WorkspaceProgressProperty));
        });
        InlineMediaHeightProperty.Changed.AddClassHandler<MainWindow>((window, _) =>
            window.ApplyInlineMediaHeight(window.GetValue(InlineMediaHeightProperty)));
    }

    private void InitializeWorkspaceMotion()
    {
        _workspaceHosts = [ChannelsRevealHost, ParticipantsRevealHost];
        UiMotion.AnimationSettingsChanged += OnWorkspaceAnimationSettingsChanged;
        Closed += (_, _) =>
        {
            UiMotion.AnimationSettingsChanged -= OnWorkspaceAnimationSettingsChanged;
            _ignoreWorkspaceProgress = true;
            Transitions?.Remove(_workspaceTransition);
        };
    }

    private void SetWorkspaceLayout(bool channels, bool members, double budget, double channelWidth,
        double memberWidth, double leftEdge, double rightEdge)
    {
        if (_viewModel is null) return;
        double[] target =
        [
            channels ? channelWidth : leftEdge,
            members ? memberWidth : rightEdge, channels ? WorkspaceSplitterWidth : 0, members ? WorkspaceSplitterWidth : 0
        ];
        var stateChanged = ChannelsRevealHost.IsExpanded != channels || ParticipantsRevealHost.IsExpanded != members;
        var sameTarget = _workspaceTarget.Length == target.Length &&
                         !target.Where((width, index) => Math.Abs(width - _workspaceTarget[index]) > .1).Any();
        _workspaceChannelsExpanded = channels;
        _workspaceMembersExpanded = members;
        _workspacePanelBudget = budget;
        if (sameTarget && !stateChanged)
        {
            if (!_workspaceAnimating) RestoreWorkspaceConstraints();
            return;
        }

        // Keep TwoWay Width bindings intact: animation only clamps transient MinWidth/MaxWidth.
        // Writing intermediate Width values would persist them as the user's preferred panel size.
        var initialized = _workspaceTarget.Length > 0;
        _workspaceStart = initialized ? [.. _workspaceApplied] : [.. target];
        _workspaceViewportStart = [.. _workspaceHosts.Select(host => host.Width)];
        _ignoreWorkspaceProgress = true;
        Transitions?.Remove(_workspaceTransition);
        foreach (var host in _workspaceHosts) host.BeginLayout();
        ChannelsRevealHost.Configure(channels,
            channels ? channelWidth : Math.Clamp(_viewModel.ChannelPanelWidth, MinimumSidePanelWidth, MaximumSidePanelWidth));
        ParticipantsRevealHost.Configure(members,
            members ? memberWidth : Math.Clamp(_viewModel.ParticipantPanelWidth, MinimumSidePanelWidth, MaximumSidePanelWidth));
        _workspaceViewportTarget = [.. _workspaceHosts.Select(host => host.RevealWidth)];
        _workspaceTarget = target;
        _workspaceAnimating = initialized && stateChanged && IsVisible && UiMotion.IsEnabled;
        SetValue(WorkspaceProgressProperty, 0d);
        _ignoreWorkspaceProgress = false;
        if (!_workspaceAnimating)
        {
            ApplyWorkspaceFrame(1);
            return;
        }

        _workspaceTransition.Duration =
            target.Sum() >= _workspaceStart.Sum() ? UiMotion.EnterDuration : UiMotion.ExitDuration;
        Transitions ??= [];
        Transitions.Add(_workspaceTransition);
        ApplyWorkspaceFrame(0);
        SetValue(WorkspaceProgressProperty, 1d);
    }

    private void ApplyWorkspaceFrame(double progress)
    {
        if (_workspaceTarget.Length == 0) return;
        progress = Math.Clamp(progress, 0, 1);
        _workspaceApplied = new double[_workspaceTarget.Length];
        for (var index = 0; index < _workspaceTarget.Length; index++)
        {
            var width = _workspaceStart[index] + (_workspaceTarget[index] - _workspaceStart[index]) * progress;
            _workspaceApplied[index] = width;
            var column = WorkspaceGrid.ColumnDefinitions[WorkspaceMotionColumns[index]];
            column.MinWidth = width;
            column.MaxWidth = width;
        }

        for (var index = 0; index < _workspaceHosts.Length; index++)
            _workspaceHosts[index].SetLayoutWidth(_workspaceViewportStart[index] +
                                                  (_workspaceViewportTarget[index] - _workspaceViewportStart[index]) *
                                                  progress);
        ChannelsSplitter.IsVisible = _workspaceApplied[2] > 0 || _workspaceTarget[2] > 0;
        ParticipantsSplitter.IsVisible = _workspaceApplied[3] > 0 || _workspaceTarget[3] > 0;
        ChannelsSplitter.IsEnabled = !_workspaceAnimating && _workspaceChannelsExpanded;
        ParticipantsSplitter.IsEnabled = !_workspaceAnimating && _workspaceMembersExpanded;
        UpdateWorkspaceMediaBounds();
        if (progress < 1) return;
        _workspaceAnimating = false;
        RestoreWorkspaceConstraints();
        UpdateWorkspaceHostSpans();
        foreach (var host in _workspaceHosts) host.EndLayout();
        CompleteWorkspaceFocus();
        if (!_workspaceMembersExpanded && !ParticipantsRevealHost.IsPeeking) DetachParticipantsContent();
    }

    private void RestoreWorkspaceConstraints()
    {
        var columns = WorkspaceGrid.ColumnDefinitions;
        columns[0].MinWidth = _workspaceChannelsExpanded ? MinimumSidePanelWidth : _workspaceTarget[0];
        columns[0].MaxWidth = _workspaceChannelsExpanded
            ? WorkspaceSideMaximum(_workspaceMembersExpanded ? _workspaceTarget[1] : 0) : _workspaceTarget[0];
        columns[4].MinWidth = _workspaceMembersExpanded ? MinimumSidePanelWidth : _workspaceTarget[1];
        columns[4].MaxWidth = _workspaceMembersExpanded
            ? WorkspaceSideMaximum(_workspaceChannelsExpanded ? _workspaceTarget[0] : 0) : _workspaceTarget[1];
        columns[1].MinWidth = 0;
        columns[1].MaxWidth = _workspaceTarget[2];
        columns[3].MinWidth = 0;
        columns[3].MaxWidth = _workspaceTarget[3];
        ChannelsSplitter.IsEnabled = _workspaceChannelsExpanded;
        ParticipantsSplitter.IsEnabled = _workspaceMembersExpanded;
    }

    private double WorkspaceSideMaximum(double neighbourWidth) =>
        Math.Clamp(_workspacePanelBudget - neighbourWidth, MinimumSidePanelWidth, MaximumSidePanelWidth);

    private void UpdateWorkspaceHostSpans()
    {
        var columnCount = WorkspaceGrid.ColumnDefinitions.Count;
        Grid.SetColumnSpan(ChannelsRevealHost, ChannelsRevealHost.IsExpanded && !_workspaceAnimating ? 1 : columnCount);
        var pinnedMembers = ParticipantsRevealHost.IsExpanded && !_workspaceAnimating;
        Grid.SetColumn(ParticipantsRevealHost, pinnedMembers ? columnCount - 1 : 0);
        Grid.SetColumnSpan(ParticipantsRevealHost, pinnedMembers ? 1 : columnCount);
    }

    private void OnWorkspaceAnimationSettingsChanged()
    {
        if (UiMotion.IsEnabled || !_workspaceAnimating) return;
        _ignoreWorkspaceProgress = true;
        Transitions?.Remove(_workspaceTransition);
        _ignoreWorkspaceProgress = false;
        ApplyWorkspaceFrame(1);
    }

    private void CompleteWorkspaceFocus()
    {
        if (_workspaceAnimating || _workspaceFocusTarget is not { IsEffectivelyVisible: true } focus) return;
        _workspaceFocusTarget = null;
        var navigation = _workspaceFocusNavigation;
        Dispatcher.UIThread.Post(() =>
        {
            if (focus.IsEffectivelyVisible) focus.Focus(navigation);
        });
    }
}
