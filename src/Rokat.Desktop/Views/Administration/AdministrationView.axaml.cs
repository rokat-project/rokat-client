using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Controls.Settings;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.ViewModels.Administration;
using Rokat.Desktop.Views.Profile;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Presents server settings with the shared settings transitions and provides clipboard and file-picker integration.</summary>
public sealed partial class AdministrationView : UserControl
{
    private AdministrationViewModel? _viewModel;
    private bool _usesCompactNavigation;
    private bool _restoreSectionsFocus;
    private bool _sectionActionHadFocus;
    private readonly NothingPageTransition _pageTransition = new();
    private int _pageRevision;
    private int? _pageOrder;
    private CancellationTokenSource? _bannerEditorLifetime;
    private Func<CancellationToken, Action, Func<Stream, CancellationToken, Task>, Task>? _metricsPicker;
    private readonly Func<string, Task<bool>> _writeClipboardText;

    public AdministrationView()
    {
        _writeClipboardText = this.TryWriteClipboardTextAsync;
        InitializeComponent();
        AdministrationPageHost.PageTransition = _pageTransition;
        KeyDown += OnAdministrationKeyDown;
        this.ObserveAttachedDataContext<AdministrationViewModel>(ObserveModel);
    }

    private void OnAdministrationKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && AdministrationPageHost.Content is AdministrationStorageView storage &&
            storage.IsEffectivelyVisible && storage.CancelCleanupFromKeyboard())
            args.Handled = true;
    }

    private void ObserveModel(AdministrationViewModel? model)
    {
        if (ReferenceEquals(_viewModel, model)) return;
        ClearPage();
        DisconnectViewAdapters();
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            LocalizationService.Current.PropertyChanged -= OnLanguageChanged;
        }

        _viewModel = model;
        _sectionActionHadFocus = false;
        UpdateNavigationLayout();
        if (model is null) return;

        _bannerEditorLifetime = new CancellationTokenSource();
        var metricsPickerLifetime = _bannerEditorLifetime.Token;
        _metricsPicker = (token, accept, write) =>
            PickMetricsDestinationAsync(accept, write, token, metricsPickerLifetime);
        model.SetMetricsDestinationPicker(_metricsPicker);
        model.SetServerBannerCropEditor(EditServerBannerAsync);
        model.SetServerCoverCropEditor(EditServerCoverAsync);
        model.SetServerBannerSourcePicker(PickServerImageAsync);
        model.SetServerCoverSourcePicker(PickServerImageAsync);
        model.SetClipboardWriter(_writeClipboardText);
        model.PropertyChanged += OnViewModelPropertyChanged;
        LocalizationService.Current.PropertyChanged += OnLanguageChanged;
        model.RefreshRolePermissionSearch();
        ShowPage();
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalizationService.Culture)) return;
        _viewModel?.RefreshRolePermissionSearch();
    }

    private void ClearPage()
    {
        _pageRevision++;
        _pageOrder = null;
        AdministrationPageHost.Content = null;
        AdministrationPageHost.ContentTemplate = null;
    }

    private void ShowPage()
    {
        if (_viewModel is not { HasAdministrationAccess: true } model)
        {
            ClearPage();
            return;
        }

        var id = model.SelectedSection?.Id ?? "overview";
        if (id.Length == 0) return;
        var templateKey = char.ToUpperInvariant(id[0]) + id[1..];
        if (AdministrationPageHost.Resources[templateKey] is not IDataTemplate template) return;
        var order = model.NavigationGroups.SelectMany(group => group.Pages).SelectMany(page => page.Tabs)
            .ToList().FindIndex(tab => tab.Section.Id == id);
        _pageTransition.Reverse = _pageOrder is { } previous && order < previous;
        _pageOrder = order;
        AdministrationPageHost.Content = template.Build(model);
        UpdateNavigationScroll(model);
    }

    private void DisconnectViewAdapters()
    {
        if (_viewModel is { } model && _metricsPicker is { } picker) model.ClearMetricsDestinationPicker(picker);
        _metricsPicker = null;
        _bannerEditorLifetime?.Cancel();
        _bannerEditorLifetime?.Dispose();
        _bannerEditorLifetime = null;
        _viewModel?.SetServerBannerCropEditor(null);
        _viewModel?.SetServerCoverCropEditor(null);
        _viewModel?.SetServerBannerSourcePicker(null);
        _viewModel?.SetServerCoverSourcePicker(null);
        _viewModel?.ClearClipboardWriter(_writeClipboardText);
    }

    private Task<ProfileCropDto?> EditServerBannerAsync(ProfileAvatarContent content, ProfileCropDto crop,
        CancellationToken token) =>
        this.EditImageCropAsync(content, crop, _bannerEditorLifetime?.Token, square: true, token: token);

    private Task<ProfileCropDto?> EditServerCoverAsync(ProfileAvatarContent content, ProfileCropDto crop,
        CancellationToken token) =>
        this.EditImageCropAsync(content, crop, _bannerEditorLifetime?.Token, banner: true,
            titleKey: "ServerCoverEditorTitle",
            hintKey: "UiImageEditorHint", token: token);

    private async Task PickServerImageAsync(CancellationToken cancellationToken,
        Func<Stream, CancellationToken, Task> consume)
    {
        if (TopLevel.GetTopLevel(this) is not { } storage) return;
        var fileType = new FilePickerFileType("PNG, JPEG, WebP, GIF")
        {
            Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"],
            MimeTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"]
        };
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            _bannerEditorLifetime?.Token ?? new CancellationToken(true));
        if (request.IsCancellationRequested) return;

        PickedLocalFile[] files;
        try
        {
            files = await storage.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = [fileType]
            }, request.Token);
        }
        catch (Exception) when (request.IsCancellationRequested)
        {
            throw new OperationCanceledException(request.Token);
        }

        if (files.Length == 0) return;

        var file = files[0];
        request.Token.ThrowIfCancellationRequested();
        Stream stream;
        try
        {
            stream = await file.OpenReadAsync();
        }
        catch (Exception) when (request.IsCancellationRequested)
        {
            throw new OperationCanceledException(request.Token);
        }

        await using (stream)
        {
            request.Token.ThrowIfCancellationRequested();
            await consume(stream, request.Token);
        }
    }

    private void OnAdministrationSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        SettingsWidth.UpdateHost(this, e.NewSize.Width);
        Classes.Set("stackedAdminFooter", e.NewSize.Width <= 680);
        Classes.Set("compactRoleFilter", e.NewSize.Width <= 480);
        Classes.Set("compactAdminHeader", e.NewSize.Width <= 460);
        var compact = e.NewSize.Width <= SettingsWidth.CompactNavigationWidth;
        if (_usesCompactNavigation == compact) return;
        var focusCurrentSection = !compact && AdministrationSectionsButton.IsFocused;
        _usesCompactNavigation = compact;
        _restoreSectionsFocus = compact && AdministrationNavigationPane.IsKeyboardFocusWithin;
        UpdateNavigationLayout();
        if (focusCurrentSection && AdministrationNavigation.IsPaneOpen) FocusCurrentSection();
    }

    private void UpdateNavigationLayout()
    {
        var hasAccess = _viewModel?.HasAdministrationAccess == true;
        AdministrationSectionsButton.IsVisible = hasAccess && _usesCompactNavigation;
        AdministrationSectionsCloseButton.IsVisible = _usesCompactNavigation;
        AdministrationNavigation.DisplayMode = _usesCompactNavigation
            ? SplitViewDisplayMode.Overlay
            : SplitViewDisplayMode.Inline;
        KeyboardNavigation.SetTabNavigation(AdministrationNavigationPane, _usesCompactNavigation
            ? KeyboardNavigationMode.Cycle
            : KeyboardNavigationMode.Continue);
        AdministrationNavigation.IsPaneOpen = hasAccess && !_usesCompactNavigation;
    }

    private void OnSectionsClick(object? sender, RoutedEventArgs e)
    {
        _restoreSectionsFocus = true;
        AdministrationNavigation.IsPaneOpen = true;
    }

    private void OnCloseSectionsClick(object? sender, RoutedEventArgs e) =>
        AdministrationNavigation.IsPaneOpen = false;

    private void OnNavigationItemClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } model) CompleteNavigationSelection(model);
    }

    private void CompleteNavigationSelection(AdministrationViewModel model)
    {
        if (!_usesCompactNavigation) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_viewModel, model) && _usesCompactNavigation) AdministrationNavigation.IsPaneOpen = false;
        }, DispatcherPriority.Loaded);
    }

    private void OnNavigationKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_usesCompactNavigation || e.Key != Key.Escape) return;
        AdministrationNavigation.IsPaneOpen = false;
        e.Handled = true;
    }

    private void OnNavigationOpened(object? sender, RoutedEventArgs e)
    {
        if (!_usesCompactNavigation) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_usesCompactNavigation && AdministrationNavigation.IsPaneOpen) FocusCurrentSection();
        }, DispatcherPriority.Loaded);
    }

    private void FocusCurrentSection(bool focus = true)
    {
        var selected = AdministrationNavigationList.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.DataContext is AdministrationPage { IsCurrent: true, IsEnabled: true } &&
                                      (!focus || button.IsEffectivelyEnabled));
        if (selected is null) return;

        if (focus || selected.TranslatePoint(default, AdministrationNavigationScroll) is not { } position ||
            position.Y >= AdministrationNavigationScroll.Viewport.Height || position.Y + selected.Bounds.Height <= 0)
            selected.BringIntoView();

        if (focus) selected.Focus();
    }

    private void OnNavigationClosed(object? sender, RoutedEventArgs e)
    {
        if (_restoreSectionsFocus && AdministrationSectionsButton.IsVisible)
            AdministrationSectionsButton.Focus();
        _restoreSectionsFocus = false;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not AdministrationViewModel model || !ReferenceEquals(model, _viewModel)) return;
        switch (e.PropertyName)
        {
            case nameof(AdministrationViewModel.ShowSectionActions):
                RestoreSectionActionFocus(model);
                return;
            case not (nameof(AdministrationViewModel.SelectedSection)
                or nameof(AdministrationViewModel.HasAdministrationAccess)):
                return;
        }
        var revision = ++_pageRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _pageRevision) return;
            UpdateNavigationLayout();
            ShowPage();
        });
    }

    private void UpdateNavigationScroll(AdministrationViewModel model)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_viewModel, model) && AdministrationNavigation.IsPaneOpen)
                FocusCurrentSection(focus: false);
        }, DispatcherPriority.Loaded);
    }

    private void OnSectionActionClick(object? sender, RoutedEventArgs e) =>
        _sectionActionHadFocus = sender is Button { IsFocused: true };

    private void RestoreSectionActionFocus(AdministrationViewModel model)
    {
        if (!_sectionActionHadFocus || model is { ShowSectionActions: true, HasSectionChanges: true }) return;
        _sectionActionHadFocus = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_viewModel, model) || !AdministrationPageTitle.IsEffectivelyVisible) return;
            if (TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() is not Control
                { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                AdministrationPageTitle.Focus();
        }, DispatcherPriority.Loaded);
    }

    private async Task PickMetricsDestinationAsync(Action accept, Func<Stream, CancellationToken, Task> write,
        CancellationToken operationToken, CancellationToken viewToken)
    {
        if (TopLevel.GetTopLevel(this) is not { } storage)
            throw new IOException("File selection is unavailable.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(operationToken, viewToken);
        linked.Token.ThrowIfCancellationRequested();
        var destination = await storage.SaveFilePickerFromLocalFolderAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = "rokat-metrics.json",
            DefaultExtension = "json",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
        }, linked.Token);
        if (destination is null)
        {
            linked.Token.ThrowIfCancellationRequested();
            return;
        }

        // Revalidate view and access before accepting the path. After this point, view detachment
        // must not interrupt opening or writing the selected file.
        linked.Token.ThrowIfCancellationRequested();
        accept();
        await using var stream = await destination.OpenWriteAsync();
        await write(stream, operationToken);
    }
}
