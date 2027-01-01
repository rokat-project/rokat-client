using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Transport.Network;
using Rokat.Desktop.ViewModels.Servers;
using Rokat.Desktop.Views.Servers;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Owns discovery requests and keyboard navigation for the lifetime of the visible page.</summary>
public sealed partial class MainWindow
{
    private PublicNetworkCardClient? _discoveryCards;
    private Button? _discoveryOpener;
    private ServerDiscoveryView? DiscoveryView => DiscoveryWorkspaceHost.Content as ServerDiscoveryView;

    private void OnDiscoverServers(object? sender, RoutedEventArgs _)
    {
        if (_viewModel is not { IsServerConnecting: false, HasServerSetup: false } model) return;
        if (model.IsDiscoveryOpen)
        {
            model.IsServerPanelOpen = false;
            DismissDiscovery();
            return;
        }

        _discoveryOpener = sender as Button;
        model.IsDiscoveryOpen = true;
    }

    private void UpdateDiscoveryWorkspace()
    {
        if (_viewModel is not { IsDiscoveryOpen: true } model)
        {
            RemoveDiscoveryWorkspace();
            return;
        }
        if (DiscoveryView is not null) return;

        _discoveryCards = new PublicNetworkCardClient();
        var network = new NetworkDiscoveryService(_discoveryCards) { MaximumRetainedIconBytes = 16 * 1024 * 1024 };
        var discovery = new ServerDiscoveryViewModel(network,
            _discoveryCards, new OfficialCatalogClient(), model.ReadDiscoverySourcesAsync,
            () => model.NetworkVoteSeed, (address, instance) =>
                model.IsDiscoveryOpen && !model.IsChatCovered
                    ? model.ShowDiscoveredServerAsync(address, instance)
                    : Task.CompletedTask,
            openVerifiedServer: (address, instance, key) =>
                model.IsDiscoveryOpen && !model.IsChatCovered
                    ? model.ShowDiscoveredServerAsync(address, instance, key)
                    : Task.CompletedTask);
        model.DiscoveryVisibilityChanged += discovery.Network.UpdateVisibility;
        var view = new ServerDiscoveryView { DataContext = discovery };
        DiscoveryWorkspaceHost.Content = view;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(DiscoveryView, view) && !model.IsChatCovered) view.FocusSearch();
        }, DispatcherPriority.Loaded);
    }

    private void RemoveDiscoveryWorkspace()
    {
        if (DiscoveryView is not { DataContext: ServerDiscoveryViewModel discovery } view) return;
        if (_viewModel is not null) _viewModel.DiscoveryVisibilityChanged -= discovery.Network.UpdateVisibility;

        if (_panelOpeners.TryGetValue(ShellPanel.Servers, out var opener) && view.IsVisualAncestorOf(opener))
            _panelOpeners.Remove(ShellPanel.Servers);
        DiscoveryWorkspaceHost.Content = null;
        discovery.Dispose();
        _discoveryCards?.Dispose();
        _discoveryCards = null;
        _discoveryOpener = null;
    }

    private void RestoreDiscoveryFocus()
    {
        if (DiscoveryView is not { } view) return;
        _panelOpeners.Remove(ShellPanel.Servers, out var opener);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DiscoveryView, view) || _viewModel?.IsChatCovered != false) return;
            if (CanRestoreFocus(opener)) opener!.Focus(NavigationMethod.Tab);
            else view.FocusSearch();
        }, DispatcherPriority.Loaded);
    }

    private void DismissDiscovery()
    {
        if (_viewModel is not { IsDiscoveryOpen: true } model) return;
        var opener = _discoveryOpener;
        model.ReturnToServer();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(model, _viewModel) || model.IsDiscoveryOpen || model.IsChatCovered) return;
            if (CanRestoreFocus(opener)) opener!.Focus(NavigationMethod.Tab);
            else if (CanRestoreFocus(NewsButton)) NewsButton.Focus(NavigationMethod.Tab);
            else ServerTabsAnchor.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }
}
