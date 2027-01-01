using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Hosts the independent Network and rokat.net searches inside the shell.</summary>
public sealed partial class ServerDiscoveryView : UserControl
{
    public ServerDiscoveryView()
    {
        InitializeComponent();
        CatalogItems.ItemsView.CollectionChanged += (_, change) =>
        {
            if (change.Action == NotifyCollectionChangedAction.Reset) CatalogScroller.ScrollToHome();
        };
        Loaded += (_, _) => LoadSelectedTab();
        DataContextChanged += (_, _) => LoadSelectedTab();
        DiscoveryTabs.SelectionChanged += (_, change) =>
        {
            if (IsLoaded && ReferenceEquals(change.Source, DiscoveryTabs) && DataContext is ServerDiscoveryViewModel model)
                model.LoadTab(DiscoveryTabs.SelectedIndex);
        };
        CatalogTools.PropertyChanged += (_, change) =>
        {
            if (change.Property != IsVisibleProperty || !CatalogTools.IsVisible || !IsLoaded) return;
            Dispatcher.UIThread.Post(() =>
            {
                var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                if (IsLoaded && CatalogQuery.IsEffectivelyVisible && IsEffectivelyEnabled &&
                    (focused is null || ReferenceEquals(focused, CatalogTab)))
                    CatalogQuery.Focus(NavigationMethod.Tab);
            }, DispatcherPriority.Loaded);
        };
        ReportForm.PropertyChanged += (_, change) =>
        {
            if (change.Property != IsVisibleProperty || !IsLoaded) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsLoaded || !IsEffectivelyEnabled) return;
                if (ReportForm.IsVisible) ReportReason.Focus(NavigationMethod.Tab);
                else FocusSearch();
            }, DispatcherPriority.Loaded);
        };
    }

    private void LoadSelectedTab()
    {
        if (IsLoaded && DataContext is ServerDiscoveryViewModel model)
            model.LoadTab(model.SelectedTabIndex);
    }

    internal bool FocusSearch()
    {
        if (DataContext is not ServerDiscoveryViewModel model || model.Catalog.HasReport) return false;
        Control target = model.SelectedTabIndex switch
        {
            1 when model.Catalog.HasLoadedCatalog => CatalogQuery,
            1 when model.Catalog.HasCatalogError => RetryCatalogButton,
            1 => CatalogTab,
            _ when model.Network.ShowNoNetworkSources => OpenCatalogButton,
            _ when model.Network.IsNetworkBusy => NetworkTab,
            _ => RefreshNetworkButton
        };
        return target.Focus(NavigationMethod.Tab) || DiscoveryTabs.Focus(NavigationMethod.Tab);
    }

    internal bool DismissReport()
    {
        if (DataContext is not ServerDiscoveryViewModel { Catalog.HasReport: true } model) return false;
        if (!model.Catalog.IsBusy) model.Catalog.CancelReportCommand.Execute(null);
        return true;
    }

    private void OnCatalogScrollChanged(object? sender, ScrollChangedEventArgs args)
    {
        if (!ReferenceEquals(args.Source, CatalogScroller) || !IsLoaded || !CatalogScroller.IsEffectivelyVisible ||
            DataContext is not ServerDiscoveryViewModel { SelectedTabIndex: 1 } model ||
            !model.Catalog.HasMoreCatalog || model.Catalog.IsCatalogBusy || model.Catalog.HasPageError) return;

        var height = CatalogScroller.Viewport.Height;
        if (height <= 0 || CatalogScroller.Extent.Height <= 0 ||
            CatalogScroller.Extent.Height - CatalogScroller.Offset.Y - height > Math.Max(240, height * 0.6)) return;
        model.Catalog.LoadMoreCatalogCommand.Execute(null);
    }



    private void OnOpenCatalog(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not ServerDiscoveryViewModel model) return;
        model.SelectedTabIndex = 1;
        Dispatcher.UIThread.Post(() => FocusSearch(), DispatcherPriority.Loaded);
    }
}
