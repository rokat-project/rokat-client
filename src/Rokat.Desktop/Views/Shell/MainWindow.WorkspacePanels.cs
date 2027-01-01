using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Controls.Shell;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Separates real panel previews from persisted expansion choices and responsive workspace layout.</summary>
public sealed partial class MainWindow
{
    private const double MinimumSidePanelWidth = 180;
    private const double MaximumSidePanelWidth = 360;
    // Two 196 DIP voice tiles, their gap and the surrounding workspace and room insets.
    private const double PreferredWorkspaceWidth = 496;
    private const double WorkspaceSplitterWidth = 8;

    private Control? _workspaceFocusTarget;
    private NavigationMethod _workspaceFocusNavigation;
    private ParticipantsView? _participantsView;
    private ViewModels.Shell.ParticipantsViewModel? _participantsModel;
    private int _participantsRevision;

    public PanelRevealHost ParticipantDirectory => ParticipantsRevealHost;

    private void OnShowChannels(object? sender, RoutedEventArgs _)
    {
        if (_viewModel is null) return;
        _workspaceFocusTarget = ChannelsCollapseButton;
        _workspaceFocusNavigation = (sender as PanelRevealHost)?.OpenNavigationMethod ?? NavigationMethod.Unspecified;
        _viewModel.OpenChannelsPanel();
        UpdateWorkspacePanels();
    }

    private void OnHideChannels(object? sender, RoutedEventArgs _)
    {
        if (_viewModel is not { } model) return;
        _workspaceFocusTarget = ChannelsRevealHost;
        _workspaceFocusNavigation = CollapseNavigation(sender);
        if (!model.ShowChannels) UpdateWorkspacePanels();
    }

    private void OnShowParticipants(object? sender, RoutedEventArgs _)
    {
        if (_viewModel is null) return;
        _workspaceFocusTarget = ParticipantsCollapseButton;
        _workspaceFocusNavigation = (sender as PanelRevealHost)?.OpenNavigationMethod ?? NavigationMethod.Unspecified;
        _viewModel.OpenParticipantsPanel();
        UpdateWorkspacePanels();
    }

    private void OnHideParticipants(object? sender, RoutedEventArgs _)
    {
        if (_viewModel is not { } model) return;
        _workspaceFocusTarget = ParticipantsRevealHost;
        _workspaceFocusNavigation = CollapseNavigation(sender);
        if (!model.ShowParticipants) UpdateWorkspacePanels();
    }

    private static NavigationMethod CollapseNavigation(object? sender)
    {
        return sender is Control control && control.Classes.Contains(":focus-visible")
            ? NavigationMethod.Tab
            : NavigationMethod.Unspecified;
    }

    private void UpdateWorkspacePanels()
    {
        if (_viewModel is null || _updatingWorkspacePanels) return;
        _updatingWorkspacePanels = true;
        try
        {
            var channelsWanted = _viewModel.IsChannelPanelVisible;
            var membersWanted = _viewModel.IsParticipantPanelVisible;
            var roomForBoth = WorkspaceGrid.Bounds.Width >=
                              PreferredWorkspaceWidth + 2 * (MinimumSidePanelWidth + WorkspaceSplitterWidth);
            if (!roomForBoth && channelsWanted && membersWanted)
            {
                // An explicit click can restore an automatically hidden panel without overwriting its neighbour's choice.
                channelsWanted = !_viewModel.PreferParticipantsWhenNarrow;
                membersWanted = _viewModel.PreferParticipantsWhenNarrow;
            }

            ChannelsRevealHost.IsVisible = _viewModel.HasChat;
            ParticipantsRevealHost.IsVisible = _viewModel.HasChat;
            HeaderVoiceStrip.Classes.Set("inSidebar", channelsWanted && !_viewModel.IsHeaderWorkspaceOpen);
            UpdateParticipantsContent(membersWanted || ParticipantsRevealHost.IsPeeking);
            UpdatePanelBounds(channelsWanted, membersWanted);

            // A preview spans the workspace but its clipped viewport alone receives input.
            // Changing its width on hover therefore never changes the reserved layout columns.
            UpdateWorkspaceHostSpans();
            CompleteWorkspaceFocus();
        }
        finally
        {
            _updatingWorkspacePanels = false;
        }
    }

    private void UpdateParticipantsContent(bool visible)
    {
        var directory = _viewModel?.Chat?.MemberDirectory;
        if (!ReferenceEquals(_participantsModel?.Directory, directory)) DetachParticipantsContent();
        if (directory is null) return;
        if (!visible)
        {
            if (_participantsView is not null) _ = DetachParticipantsAfterPeekAsync(++_participantsRevision);
            return;
        }

        _participantsRevision++;
        if (_participantsView is null)
        {
            _participantsModel = new ViewModels.Shell.ParticipantsViewModel(directory);
            _participantsView = new ParticipantsView { DataContext = _participantsModel };
            ParticipantsContentHost.Content = _participantsView;
        }

        RefreshParticipantsPresentation();
    }

    private async Task DetachParticipantsAfterPeekAsync(int revision)
    {
        if (UiMotion.IsEnabled) await Task.Delay(UiMotion.ExitDuration);
        if (revision == _participantsRevision && !_workspaceMembersExpanded && !ParticipantsRevealHost.IsPeeking &&
            !_workspaceAnimating) DetachParticipantsContent();
    }

    private void RefreshParticipantsPresentation()
    {
        if (_viewModel is not { } shell || _participantsModel is not { } model ||
            !ReferenceEquals(model.Directory, shell.Chat?.MemberDirectory)) return;
        model.IsServerConnecting = shell.IsServerConnecting;
    }

    private void DetachParticipantsContent()
    {
        _participantsRevision++;
        _participantsView = null;
        _participantsModel = null;
        ParticipantsContentHost.Content = null;
    }

    private void UpdatePanelBounds(bool channelsVisible, bool membersVisible)
    {
        if (_viewModel is null) return;
        var grid = WorkspaceGrid;
        var leftEdge = !channelsVisible && ChannelsRevealHost.IsVisible ? PanelRevealHost.CollapsedWidth : 0;
        var rightEdge = !membersVisible && ParticipantsRevealHost.IsVisible ? PanelRevealHost.CollapsedWidth : 0;
        var panels = (channelsVisible ? 1 : 0) + (membersVisible ? 1 : 0);
        var budget = Math.Max(0, grid.Bounds.Width - leftEdge - rightEdge - PreferredWorkspaceWidth -
                                 panels * WorkspaceSplitterWidth);
        var (channelWidth, memberWidth) = CalculateSidePanelWidths(budget,
            channelsVisible ? _viewModel.ChannelPanelWidth : 0, membersVisible ? _viewModel.ParticipantPanelWidth : 0);
        SetWorkspaceLayout(channelsVisible, membersVisible, budget, channelWidth, memberWidth, leftEdge, rightEdge);
        UpdateWorkspaceMediaBounds();
    }

    internal static (double Channels, double Participants) CalculateSidePanelWidths(double budget,
        double requestedChannels, double requestedParticipants)
    {
        var requested = requestedChannels + requestedParticipants;
        if (requested <= budget) return (requestedChannels, requestedParticipants);

        var minimumChannels = requestedChannels > 0 ? MinimumSidePanelWidth : 0;
        var minimumParticipants = requestedParticipants > 0 ? MinimumSidePanelWidth : 0;
        var minimum = minimumChannels + minimumParticipants;
        if (budget <= minimum) return (minimumChannels, minimumParticipants);

        // Shrink only the part each panel requested above its minimum.
        var retained = (budget - minimum) / (requested - minimum);
        return (minimumChannels + (requestedChannels - minimumChannels) * retained,
            minimumParticipants + (requestedParticipants - minimumParticipants) * retained);
    }
}
