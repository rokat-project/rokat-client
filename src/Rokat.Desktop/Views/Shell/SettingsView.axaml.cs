using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Settings;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Creates the visible settings page on demand and preserves navigation direction during transitions.</summary>
public sealed partial class SettingsView : UserControl
{
    private static readonly string[] TabOrder =
        ["profile", "devices", "sound", "notifications", "binds", "games", "general", "interface", "about"];
    private MainWindowViewModel? _model;
    private int _pageRevision;
    private int? _pageOrder;
    private readonly Dictionary<string, (int Section, double Offset)> _positions = [];

    public SettingsView()
    {
        InitializeComponent();
        SettingsPageHost.AddHandler(SelectingItemsControl.SelectionChangedEvent, OnSectionChanged);
        SizeChanged += (_, args) =>
        {
            SettingsWidth.UpdateHost(this, args.NewSize.Width);
            SettingsNavigation.Classes.Set("dense", args.NewSize.Height < 670);
            RevealSelectedTab();
        };
        this.ObserveAttachedDataContext<MainWindowViewModel>(ObserveModel);
    }

    private void ObserveModel(MainWindowViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        StopObserving();
        _model = model;
        if (_model is null) return;
        _model.PropertyChanged += OnModelChanged;
        ShowPage();
    }

    private void StopObserving()
    {
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        _model = null;
        _pageOrder = null;
        _positions.Clear();
        _pageRevision++;
        SettingsPageHost.Content = null;
    }

    private void ShowPage()
    {
        if (_model is not { } model) return;
        var tab = model.SettingsTab;
        var order = Array.IndexOf(TabOrder, tab);
        if (order < 0)
        {
            tab = "general";
            order = Array.IndexOf(TabOrder, tab);
        }

        if (_pageOrder is { } last && SettingsPageHost.Content is Control previousPage)
            _positions[TabOrder[last]] = (Sections(previousPage)?.SelectedIndex ?? 0, Scroll(previousPage)?.Offset.Y ?? 0);

        SettingsPageHost.IsTransitionReversed = _pageOrder is { } previous && order < previous;
        _pageOrder = order;
        var pageModel = model.SelectedSettingsPage;
        var templateKey = char.ToUpperInvariant(tab[0]) + tab[1..];
        var page = pageModel is null ? null : ((IDataTemplate)Resources[templateKey]!).Build(pageModel);
        page?.DataContext = pageModel;
        SettingsPageHost.Content = page;
        if (page is not null && _positions.TryGetValue(tab, out var saved))
        {
            if (Sections(page) is { } sections) sections.SelectedIndex = saved.Section;
            if (saved.Offset > 0) Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(page, SettingsPageHost.Content) && Scroll(page) is { } scroll)
                    scroll.Offset = new(0, saved.Offset);
            }, DispatcherPriority.Loaded);
        }
        RevealSelectedTab();
        RevealNetworkSection();
    }

    private void RevealNetworkSection()
    {
        if (_model?.FocusNetworkSection != true) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_model is not { FocusNetworkSection: true } model || SettingsPageHost.Content is not Control page)
                return;
            var name = model.IsGeneralSettingsTab ? "RecommendationsSwitch" : "ProfileSyncSwitch";
            var target = page.GetVisualDescendants().OfType<ToggleSwitch>().FirstOrDefault(x => x.Name == name);
            if (target is null) return;
            model.FocusNetworkSection = false;
            if (model.NetworkSettings?.IsCodeVisible == true) return;
            target.Focus();
            target.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnSectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (args.Source is ListBox sections && sections.Classes.Contains("settingsSubtabs") &&
            SettingsPageHost.Content is Control page)
            Scroll(page)?.ScrollToHome();
    }

    private static ListBox? Sections(Control page) => page.GetLogicalDescendants().OfType<ListBox>()
        .FirstOrDefault(list => list.Classes.Contains("settingsSubtabs"));

    private static ScrollViewer? Scroll(Control page) => page.GetLogicalDescendants().OfType<ScrollViewer>()
        .FirstOrDefault(scroll => scroll.Classes.Contains("settingsContent") || scroll.Name == "ProfileFormScroll");

    private void OnConfirmMicReset(object? sender, RoutedEventArgs args)
    {
        ResetMic.Flyout?.Hide();
        if (_model is { IsSoundSettingsTab: true, Voice: { } voice }) voice.ResetAudioProcessingCommand.Execute(null);
    }

    private void OnCancelMicReset(object? sender, RoutedEventArgs args) => ResetMic.Flyout?.Hide();

    private void RevealSelectedTab()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_model is null) return;
            SettingsTabs.Children.OfType<Button>()
                .FirstOrDefault(button => Equals(button.CommandParameter, _model.SettingsTab))?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _model)) return;
        if (args.PropertyName == nameof(MainWindowViewModel.FocusNetworkSection)) RevealNetworkSection();
        if (args.PropertyName != nameof(MainWindowViewModel.SelectedSettingsPage)) return;
        var revision = ++_pageRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision == _pageRevision) ShowPage();
        });
    }
}
