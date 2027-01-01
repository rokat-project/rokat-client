using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lucide.Avalonia;
using Rokat.Client.Core.Appearance;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.ViewModels.Video;
using Rokat.Desktop.Views.Video;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Hosts the communication workspace and restores shell panel focus after keyboard dismissal.</summary>
public sealed partial class MainWindow : Window
{
    private MainWindowViewModel? _viewModel;
    private VideoViewModel? _videoModel;
    private bool _accentApplied;
    private bool _connectionLinkDialogOpen;
    private Flyout? _profileFlyout;
    private bool _updatingWorkspacePanels;
    private string? _appliedAccentColor;
    private Control? _beforeUnsavedChanges;
    private readonly Dictionary<ShellPanel, Control> _panelOpeners = [];
    private static readonly ShellPanel[] PanelOrder = [ShellPanel.Servers, ShellPanel.Settings, ShellPanel.Catalog];

    private void OnServerPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (sender is not Button { DataContext: Models.Video.ServerNavigationItem item } button || _viewModel is not { } model ||
            !args.GetCurrentPoint(button).Properties.IsRightButtonPressed) return;

        OpenServerContextMenu(button, item, model);
        args.Handled = true;
    }

    private void OnServerKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.ServerMenu, args) ||
            sender is not Button { DataContext: Models.Video.ServerNavigationItem item } button || _viewModel is not { } model)
            return;

        OpenServerContextMenu(button, item, model);
        args.Handled = true;
    }

    private void OnCustomServerMenuKeyDown(object? sender, KeyEventArgs args)
    {
        if (ShortcutBindings.HasOverride(ShortcutAction.ServerMenu) &&
            args.Source is Button { DataContext: Models.Video.ServerNavigationItem } button)
            OnServerKeyDown(button, args);
    }

    private void OpenServerContextMenu(Button button, Models.Video.ServerNavigationItem item, MainWindowViewModel model)
    {
        var copy = new MenuItem
        {
            Header = Localization.Strings.Get("CopyServerLink"),
            Icon = MenuIcon(LucideIconKind.Link),
            Command = model.CopyServerLinkCommand,
            CommandParameter = item
        };
        var includeInNews = new MenuItem
        {
            Header = Localization.Strings.Get("NewsIncludeServer"),
            Icon = MenuIcon(LucideIconKind.Newspaper),
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = model.IsNewsFeedEnabled(item.Entry),
            Command = model.ToggleNewsFeedCommand,
            CommandParameter = item.Entry
        };
        var information = new MenuItem
        {
            Header = Localization.Strings.Get("ServerAbout"),
            Icon = MenuIcon(LucideIconKind.Info),
            Command = model.OpenServerInformationCommand,
            CommandParameter = item
        };
        var disconnect = new MenuItem
        {
            Header = Localization.Strings.Get("DisconnectServer"),
            Icon = MenuIcon(LucideIconKind.Unplug),
            Command = model.DisconnectServerItemCommand,
            CommandParameter = item
        };
        var remove = new MenuItem
        {
            Header = Localization.Strings.Get("RemoveServer"),
            Icon = MenuIcon(LucideIconKind.ServerOff),
            Command = model.RemoveServerItemCommand,
            CommandParameter = item
        };
        // Capture the clicked server before the popup opens or closes; its detached tree is not a source of command parameters.
        var menu = new ContextMenu();
        menu.Items.Add(information);
        menu.Items.Add(includeInNews);
        menu.Items.Add(copy);
        menu.Items.Add(disconnect);
        menu.Items.Add(remove);
        if (model.HasServerProfileToDelete(item.Entry))
            menu.Items.Add(new MenuItem
            {
                Header = Localization.Strings.Get("ServerProfileDeleteAction"),
                Icon = MenuIcon(LucideIconKind.UserRoundX),
                Classes = { "danger" },
                Command = model.DeleteServerProfileCommand,
                CommandParameter = item.Entry
            });
        menu.Items.Add(new Separator());
        var everyone = model.GetEveryoneServerPermissions(item.Entry);
        menu.Items.Add(AdminItem("TrackedLinkCreate", LucideIconKind.TicketPlus,
            everyone.HasFlag(ChannelPermission.OpenAdminPanel | ChannelPermission.ManageConnectionLinks), async () =>
        {
            if (_connectionLinkDialogOpen) return;
            _connectionLinkDialogOpen = true;
            try
            {
                if (await model.PrepareConnectionLinkCreationAsync(item.Entry) is not { } links) return;
                if (!ReferenceEquals(_viewModel, model) || !IsVisible)
                {
                    links.Dispose();
                    return;
                }

                var dialog = new Servers.ConnectionLinkCreateWindow(links);
                using var cover = ModalBackground.CoverWindow(this);
                await dialog.ShowDialog(this);
            }
            finally
            {
                _connectionLinkDialogOpen = false;
            }
        }));
        if (model.CanOpenServerAdministration(item.Entry))
        {
            var administration = new MenuItem
            {
                Header = Localization.Strings.Get("UiServerSettings"),
                Icon = MenuIcon(LucideIconKind.Settings),
                Command = model.OpenServerAdministrationCommand,
                CommandParameter = item.Entry
            };
            MarkAdminMenuItem(administration, everyone.HasFlag(ChannelPermission.OpenAdminPanel));
            menu.Items.Add(administration);
        }
        menu.Opened += (_, _) =>
        {
            _serverTabsMenuOpen = true;
            UpdateServerTabsReveal();
        };
        menu.Closed += (_, _) =>
        {
            _serverTabsMenuOpen = false;
            UpdateServerTabsReveal();
        };
        menu.Open(button);
    }

    private Task WriteClipboardTextAsync(string text)
    {
        var clipboard = Clipboard ?? throw new InvalidOperationException("Clipboard is unavailable.");
        return clipboard.SetTextAsync(text);
    }

    private Task LaunchProfileLinkAsync(Uri uri) => this.LaunchUriIfAvailableAsync(uri,
        static error => Serilog.Log.Debug(error, "Could not open a profile link in the system browser"));

    private enum ShellPanel
    {
        Settings,
        Catalog,
        Servers
    }

    internal Control[] PageActionTargets => [TopBarSurface, FullPageCallBar, StreamPreviewHost];

    internal Control[] ModalBackgroundTargets =>
    [
        TopBarSurface, WorkspaceGrid, FullPageSurface, ServerPanel, StreamPreviewHost
    ];

    public MainWindow()
    {
        InitializeComponent();
        ServerPanel.PropertyChanged += (_, args) =>
        {
            if (args.Property != IsVisibleProperty || ServerPanel.IsVisible || _viewModel?.IsServerPanelOpen == true)
                return;
            _viewModel?.CompleteClosingServerPanel();
            ServerDetailsContentHost.Content = null;
        };
        AddServerSection.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !AddServerSection.IsVisible)
                _viewModel?.CompleteClosingAddServer();
        };
        ServerDetailsSection.PropertyChanged += (_, args) =>
        {
            if (!(args.Property == IsVisibleProperty && !ServerDetailsSection.IsVisible &&
                _viewModel?.IsAddingServer == true)) return;

            ServerDetailsContentHost.Content = null;
            _viewModel.CompleteHidingServerDetails();
        };
        ServerTabsList.AddHandler(PointerWheelChangedEvent, OnServerTabsWheel, RoutingStrategies.Tunnel);
        InitializeWorkspaceMotion();
        ParticipantsRevealHost.PeekChanged += UpdateWorkspacePanels;
        InitializeInlineMedia();
        AddHandler(PointerPressedEvent, (_, _) => _memberMenuRevision++, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnCustomServerMenuKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnCallShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnShellKeyDown, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, OnProfileTargetPressed, RoutingStrategies.Bubble, true);
        AddHandler(MarkdownTextBlock.ProfileMentionRequestedEvent, OnProfileMentionRequested);
        AddHandler(PointerPressedEvent, OnAdminTargetPressed, RoutingStrategies.Bubble, true);
        AddHandler(ContextRequestedEvent, OnMemberContextRequested, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, OnShellFocusChanged, RoutingStrategies.Bubble, true);
        SizeChanged += (_, _) => UpdateWorkspacePanels();
        WorkspaceGrid.SizeChanged += (_, _) => UpdateWorkspacePanels();
        DataContextChanged += (_, _) =>
        {
            DetachViewModel();

            CloseServerLeaveConfirmation();
            CloseServerTrustChangeConfirmation();
            CloseTemporaryRoomWindow();
            if (_contextAdministrationModel is not null)
                _contextAdministrationModel.PropertyChanged -= OnContextAdministrationPresentationChanged;
            _contextAdministrationModel = null;
            _contextAdministrationOpener = null;
            _panelOpeners.Clear();
            DetachParticipantsContent();
            SettingsContentHost.Content = null;
            CatalogPanel.Content = null;
            ServerDetailsContentHost.Content = null;
            NewsWorkspaceHost.Content = null;
            DirectMessagesWorkspaceHost.Content = null;
            _viewModel = DataContext as MainWindowViewModel;
            UpdateSettingsContent();
            UpdateCatalogContent();
            UpdateDeferredContent();
            RealizeAuxiliaryWorkspaces();
            UpdateServerDetailsContent();
            ObserveVideoModel();
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += OnViewModelChanged;
                _viewModel.UnsavedChanges.PropertyChanged += OnUnsavedChangesChanged;
                ShowUnsavedChanges(_viewModel.UnsavedChanges.IsOpen);
                _viewModel.SetProfileImagePicker(this.PickProfileImageAsync);
                _viewModel.SetProfileArchivePicker(this.PickProfileArchiveToSaveAsync);
                _viewModel.DiagnosticExportPresenter = address => ClientDiagnosticExportWindow.ShowForAsync(this, address);
                _viewModel.SetClipboardTextProvider(this.TryReadClipboardTextAsync);
                _viewModel.SetClipboardTextWriter(WriteClipboardTextAsync);
                _viewModel.SetChannelLinkClipboardWriter(this.TryWriteClipboardTextAsync);
                _viewModel.SetOfficialNewsLauncher(this.LaunchUriIfAvailableAsync);
                _viewModel.SetProfileLinkLauncher(LaunchProfileLinkAsync);
                _viewModel.SetServerLeaveConfirmation(ConfirmServerLeaveAsync);
                _viewModel.SetServerTrustChangeConfirmation(ConfirmServerTrustChangeAsync);
            }

            ApplyServerDecoration();
            UpdateWorkspacePanels();
            UpdateModalBackgrounds();
            UpdateServerTabsReveal();
        };
        Closed += (_, _) =>
        {
            if (_contextAdministrationModel is not null)
                _contextAdministrationModel.PropertyChanged -= OnContextAdministrationPresentationChanged;
            _contextAdministrationModel = null;
            SettingsContentHost.Content = null;
            ConversationContentHost.Content = null;
            NewsWorkspaceHost.Content = null;
            DirectMessagesWorkspaceHost.Content = null;
            CatalogPanel.Content = null;
            DetachParticipantsContent();
            ServerDetailsContentHost.Content = null;
            DetachVideoModel();
            MediaContentHost.Children.Clear();
            DetachViewModel();

            CloseServerLeaveConfirmation();
            CloseServerTrustChangeConfirmation();
            CloseTemporaryRoomWindow();
        };
    }

    private void DetachViewModel()
    {
        RemoveDiscoveryWorkspace();
        if (_viewModel is not { } model) return;
        model.PropertyChanged -= OnViewModelChanged;
        model.UnsavedChanges.PropertyChanged -= OnUnsavedChangesChanged;
        model.UnsavedChanges.Cancel();
        ShowUnsavedChanges(false);
        model.SetProfileImagePicker(null);
        model.SetProfileArchivePicker(null);
        model.DiagnosticExportPresenter = null;
        model.SetClipboardTextProvider(null);
        model.SetClipboardTextWriter(null);
        model.SetChannelLinkClipboardWriter(null);
        model.SetOfficialNewsLauncher(null);
        model.SetProfileLinkLauncher(null);
        model.SetServerLeaveConfirmation(null);
        model.SetServerTrustChangeConfirmation(null);
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(MainWindowViewModel.IsDiscoveryOpen):
                UpdateDiscoveryWorkspace();
                break;
            case nameof(MainWindowViewModel.IsHeaderWorkspaceOpen):
                UpdateServerTabsReveal();
                UpdateWorkspacePanels();
                break;
            case nameof(MainWindowViewModel.ActiveContext):
                _memberMenuRevision++;
                _pointerMenu?.Close();
                _workspaceFocusTarget = null;
                ChannelsRevealHost.ResetPeek();
                ParticipantsRevealHost.ResetPeek();
                UpdateWorkspacePanels();
                break;
            case nameof(MainWindowViewModel.IsSettingsOpen):
                UpdateSettingsContent();
                break;
            case nameof(MainWindowViewModel.IsCatalogOpen):
                UpdateCatalogContent();
                break;
        }
        switch (args.PropertyName)
        {
            case nameof(MainWindowViewModel.IsServerPanelOpen) or nameof(MainWindowViewModel.IsAddingServer)
                or nameof(MainWindowViewModel.IsViewingServerInformation) or nameof(MainWindowViewModel.ActiveContext)
                or nameof(MainWindowViewModel.ShowSetupConnection):
                UpdateServerDetailsContent();
                ServerPanelActionsButton.Flyout?.Hide();
                if (IsPanelOpen(ShellPanel.Servers))
                {
                    ServerPanelDiagnosticDetails.IsExpanded = false;
                    ServerPanelScroll.Offset = default;
                }
                break;
            case nameof(MainWindowViewModel.ServerPanelHasError) when _viewModel?.ServerPanelHasError != true:
                ServerPanelDiagnosticDetails.IsExpanded = false;
                break;
            case nameof(MainWindowViewModel.ServerPanelHasActions) when _viewModel?.ServerPanelHasActions != true:
                ServerPanelActionsButton.Flyout?.Hide();
                break;
            case nameof(MainWindowViewModel.IsContextAdminOpen):
                UpdateContextAdministrationFocus();
                break;
            case nameof(MainWindowViewModel.IsTemporaryRoomFormOpen):
                UiEvent.Observe(UpdateTemporaryRoomWindowAsync());
                break;
            case nameof(MainWindowViewModel.Voice):
                ObserveVideoModel();
                break;
            case nameof(MainWindowViewModel.Chat) or nameof(MainWindowViewModel.IsChatCovered)
                or nameof(MainWindowViewModel.ShowChannelConversation):
                UpdateDeferredContent();
                break;
            case nameof(MainWindowViewModel.ShowNewsWorkspace) or nameof(MainWindowViewModel.IsDirectMessagesOpen)
                or nameof(MainWindowViewModel.DirectMessages):
                RealizeAuxiliaryWorkspaces();
                break;
        }

        switch (args.PropertyName)
        {
            case nameof(MainWindowViewModel.IsServerPanelOpen) or nameof(MainWindowViewModel.HasChat):
                UpdateServerTabsReveal();
                if (args.PropertyName == nameof(MainWindowViewModel.IsServerPanelOpen) &&
                    _viewModel is { IsServerPanelOpen: false } model)
                {
                    if (model.IsDiscoveryOpen) RestoreDiscoveryFocus();
                    else if (model.IsSettingsOpen)
                        Dispatcher.UIThread.Post(() => FocusPanel(ShellPanel.Settings), DispatcherPriority.Loaded);
                    else if (model.IsCatalogOpen)
                        Dispatcher.UIThread.Post(() => FocusPanel(ShellPanel.Catalog), DispatcherPriority.Loaded);
                }
                break;
            case nameof(MainWindowViewModel.IsProfileCardOpen) when _viewModel?.IsProfileCardOpen != true:
                _profileFlyout?.Hide();
                break;
            case nameof(MainWindowViewModel.IsChatCovered) or nameof(MainWindowViewModel.IsCatalogOpen)
                or nameof(MainWindowViewModel.IsSettingsOpen):
                UpdateModalBackgrounds();
                break;
            case nameof(MainWindowViewModel.IsServerConnecting):
                RefreshParticipantsPresentation();
                break;
        }

        var panel = args.PropertyName switch
        {
            nameof(MainWindowViewModel.IsSettingsOpen) => ShellPanel.Settings,
            nameof(MainWindowViewModel.IsCatalogOpen) => ShellPanel.Catalog,
            nameof(MainWindowViewModel.IsServerPanelOpen) => ShellPanel.Servers,
            _ => (ShellPanel?)null
        };
        if (panel is { } openedPanel && IsPanelOpen(openedPanel))
        {
            if (FocusManager.GetFocusedElement() is Control focused &&
                PanelOpeners(openedPanel).Any(opener => ReferenceEquals(opener, focused)))
                _panelOpeners[openedPanel] = focused;
            Dispatcher.UIThread.Post(() => FocusPanel(openedPanel));
        }
        else if (IsPanelOpen(ShellPanel.Servers) &&
                 args.PropertyName is nameof(MainWindowViewModel.IsAddingServer)
                     or nameof(MainWindowViewModel.IsViewingServerInformation)
                     or nameof(MainWindowViewModel.ShowPasswordPrompt))
        {
            Dispatcher.UIThread.Post(() => FocusPanel(ShellPanel.Servers), DispatcherPriority.Loaded);
        }

        switch (args.PropertyName)
        {
            case nameof(MainWindowViewModel.ShowChannels) or nameof(MainWindowViewModel.IsChannelPanelVisible)
                or nameof(MainWindowViewModel.IsParticipantPanelVisible) or nameof(MainWindowViewModel.ChannelPanelWidth)
                or nameof(MainWindowViewModel.ParticipantPanelWidth):
                UpdateWorkspacePanels();
                break;
            case nameof(MainWindowViewModel.ServerAppearance) or nameof(MainWindowViewModel.EnableServerDecoration)
                or nameof(MainWindowViewModel.SelectedTheme):
                ApplyServerDecoration();
                break;
        }
    }

    private void UpdateServerDetailsContent()
    {
        if (_viewModel is not { IsServerPanelOpen: true, IsAddingServer: false } model) return;

        var details = model.DisplayedServerDetails;
        if (!ReferenceEquals(ServerDetailsContentHost.Content, details))
            ServerDetailsContentHost.Content = details;
    }

    private void UpdateModalBackgrounds()
    {
        // Keep window-level results together with the active surface's own notifications.
        WindowNotifications.Target = _viewModel switch
        {
            { IsContextAdminOpen: true } => ContextAdminNotifications,
            { IsAdministrationOpen: true } => AdminNotifications,
            { IsServerPanelOpen: true } => ServerNotifications,
            { IsCatalogOpen: true } when CatalogPanel.Content is Files.FileCatalogView catalog => catalog.Notifications,
            { IsSettingsOpen: true } when SettingsContentHost.Content is SettingsView settings => settings.Notifications,
            _ => null
        };
    }

    private void UpdateSettingsContent()
    {
        if (_viewModel?.IsSettingsOpen == true)
        {
            if (SettingsContentHost.Content is not SettingsView) SettingsContentHost.Content = new SettingsView();
            return;
        }

        ClearPageContent(SettingsContentHost, ShellPanel.Settings);
    }

    private void UpdateCatalogContent()
    {
        if (_viewModel is { IsCatalogOpen: true, Chat.Catalog: { } catalog })
            CatalogPanel.Content = new Files.FileCatalogView { DataContext = catalog };
        else
            ClearPageContent(CatalogPanel, ShellPanel.Catalog);
    }

    private void ClearPageContent(ContentControl host, ShellPanel panel)
    {
        var restoreFocus = host.Content is Control content && IsActive &&
                           (FocusManager.GetFocusedElement() is not Visual focused ||
                            content.IsVisualAncestorOf(focused));
        host.Content = null;
        if (restoreFocus)
            // Let the destination page take focus before falling back to the opener.
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsActive || _viewModel is not { IsHeaderWorkspaceOpen: false, IsChatCovered: false } ||
                    FocusManager.GetFocusedElement() is not null)
                    return;
                _panelOpeners.TryGetValue(panel, out var recorded);
                var opener = CanRestoreFocus(recorded)
                    ? recorded
                    : PanelOpeners(panel).Concat(PanelOpeners(ShellPanel.Servers))
                        .FirstOrDefault(CanRestoreFocus);
                opener?.Focus();
            });
    }

    private void UpdateDeferredContent()
    {
        if (_viewModel?.Chat is not { } chat)
        {
            ConversationContentHost.Content = null;
            return;
        }

        // Keep one conversation across server switches, but do not build its forum,
        // player and transfer chart before a conversation exists.
        if (ConversationContentHost.Content is not Chat.TextChatView conversation)
            ConversationContentHost.Content = conversation = new Chat.TextChatView();
        conversation.DataContext = chat;
        conversation.IsCompact = false;
        conversation.IsReadingSuppressed = !_viewModel.ShowChannelConversation || _viewModel.IsChatCovered ||
                                           _videoModel?.IsViewerFullscreen == true;
    }

    private void RealizeAuxiliaryWorkspaces()
    {
        if (_viewModel?.IsDiscoveryOpen == true) UpdateDiscoveryWorkspace();
        // Retain each realized view so switching workspaces preserves its scroll position.
        if (_viewModel?.ShowNewsWorkspace == true)
            NewsWorkspaceHost.Content ??= new NewsFeedView();
        if (_viewModel is { IsDirectMessagesOpen: true, DirectMessages: not null })
            DirectMessagesWorkspaceHost.Content ??= new Chat.DirectMessagesView();
    }

    private void ObserveVideoModel()
    {
        var video = _viewModel?.Voice?.Video;
        if (ReferenceEquals(_videoModel, video)) return;
        DetachVideoModel();
        _videoModel = video;
        MediaContentHost.Children.Clear();
        if (_videoModel is not null)
        {
            _videoModel.PropertyChanged += OnVideoPresentationChanged;
            _videoModel.ViewerExpandRequested += RevealExpandedViewer;
        }
        UpdateMediaContent();
    }

    private void DetachVideoModel()
    {
        if (_videoModel is null) return;
        _videoModel.PropertyChanged -= OnVideoPresentationChanged;
        _videoModel.ViewerExpandRequested -= RevealExpandedViewer;
        _videoModel = null;
    }

    private void RevealExpandedViewer()
    {
        // A personal call stays in its conversation when expanded there.
        if (_viewModel is not { IsHeaderWorkspaceOpen: true } model) return;
        if (model.ShowDirectMessagesWorkspace && model.DirectMessages is { IsCallConversationOpen: true } &&
            _videoModel?.IsViewingCallScreen == true) return;
        if (model.HasChat)
        {
            model.ReturnToServer();
            return;
        }

        // A global call can outlive the server chat. Returning the detached viewer restores its preview.
        if (_videoModel is not { IsViewerExpanded: true } video) return;
        video.MinimizeViewerCommand.Execute(null);
        video.DetachViewerCommand.Execute(null);
    }

    private void OnVideoPresentationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(VideoViewModel.IsPublishPanelOpen)
            or nameof(VideoViewModel.IsViewerExpanded) or nameof(VideoViewModel.IsViewerFullscreen))) return;

        UpdateMediaContent();
        UpdateWorkspaceMediaBounds();
        UpdateDeferredContent();
    }

    private void OnFullPageCallAction(object? sender, RoutedEventArgs args)
    {
        // The corner viewer stays out of the way of settings and file transfers.
        if (_viewModel is not { DirectMessages.CallVideo: { } video } model ||
            args.Source is not Button button || button.Command != video.WatchCallScreenCommand) return;
        model.ReturnToServer();
    }

    private void UpdateMediaContent()
    {
        if (_videoModel is { } video && (video.IsViewerExpanded || video.IsPublishPanelOpen) &&
            MediaContentHost.Children.Count == 0)
            MediaContentHost.Children.Add(new VideoView { DataContext = video });
    }

    private void OnShellFocusChanged(object? sender, FocusChangedEventArgs args)
    {
        if (args.Source is not Control focused) return;
        if (DiscoveryView?.IsVisualAncestorOf(focused) == true)
            _panelOpeners[ShellPanel.Servers] = focused;
        foreach (var panel in PanelOrder)
            if (!IsPanelOpen(panel) && PanelOpeners(panel).Any(opener => ReferenceEquals(opener, focused)))
                _panelOpeners[panel] = focused;
    }

    private void FocusPanel(ShellPanel panel)
    {
        if (!IsPanelOpen(panel) || PanelControl(panel) is not { IsEffectivelyEnabled: true } container) return;
        if (panel == ShellPanel.Catalog)
        {
            (CatalogPanel.Content as Files.FileCatalogView)?.FocusSearch();
            return;
        }
        var controls = container.GetVisualDescendants().OfType<Control>().Where(CanRestoreFocus).ToArray();
        Control? target;
        if (panel == ShellPanel.Settings)
        {
            target = controls.OfType<Button>().FirstOrDefault(button =>
                button.Classes.Contains("settingsTab") && button.Classes.Contains("current"));
        }
        else
        {
            target = _viewModel is { IsAddingServer: true } or { IsServerConnectionPanelVisible: true, ShowPasswordPrompt: true }
                ? controls.OfType<TextBox>().FirstOrDefault()
                : null;
            target ??= controls.OfType<Button>().FirstOrDefault(button =>
                button.Classes.Contains("serverPanelAction") && button.Classes.Contains("accent"));
        }
        (target ?? controls.FirstOrDefault())?.Focus();
    }

    private void OnUnsavedChangesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(UnsavedChangesPrompt.IsOpen) && sender is UnsavedChangesPrompt prompt)
            ShowUnsavedChanges(prompt.IsOpen);
    }

    private void ShowUnsavedChanges(bool show)
    {
        if (show == UnsavedChangesOverlay.IsVisible) return;
        if (show) _beforeUnsavedChanges = FocusManager?.GetFocusedElement() as Control;
        UnsavedChangesOverlay.IsVisible = show;
        WorkspaceSurface.IsEnabled = !show;
        if (show)
        {
            UnsavedChangesOverlay.FocusCancel();
            Dispatcher.UIThread.Post(() =>
            {
                if (UnsavedChangesOverlay.IsVisible && !UnsavedChangesOverlay.IsKeyboardFocusWithin)
                    UnsavedChangesOverlay.FocusCancel();
            }, DispatcherPriority.Loaded);
            return;
        }

        if (_beforeUnsavedChanges is { } control && CanRestoreFocus(control)) control.Focus();
        _beforeUnsavedChanges = null;
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || _viewModel is not { } model) return;
        if (model.UnsavedChanges.IsOpen)
        {
            if (args.Key == Key.Escape || ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
            {
                model.UnsavedChanges.Cancel();
                args.Handled = true;
            }
            return;
        }
        HandleWorkspaceShortcut(model, args);
        if (args.Handled) return;
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
            DismissShellOverlay(model, args);
        if (!args.Handled) HandleIncomingCallShortcut(model, args);
    }

    private void DismissShellOverlay(MainWindowViewModel model, KeyEventArgs args)
    {
        if (!model.IsChatCovered && _videoModel is { IsViewerFullscreen: true } &&
            (!model.IsHeaderWorkspaceOpen ||
             model.ShowDirectMessagesWorkspace && model.DirectMessages?.IsInlineCallFullscreen == true))
        {
            _videoModel.ToggleViewerFullscreenCommand.Execute(null);
            args.Handled = true;
            return;
        }

        if (model.TryDismissWorkspaceOverlay())
        {
            args.Handled = true;
            return;
        }

        if (!model.IsChatCovered && model.ShowChannelConversation &&
            model.Chat is { IsPinsOpen: true, PinsPanel: { } pins } &&
            ConversationContentHost.Content is Chat.TextChatView { IsEffectivelyEnabled: true, IsEffectivelyVisible: true } chat)
        {
            pins.CloseCommand.Execute(null);
            chat.FindControl<Button>("PinsButton")?.Focus();
            args.Handled = true;
            return;
        }

        foreach (var panel in PanelOrder)
        {
            if (!IsPanelOpen(panel)) continue;
            switch (panel)
            {
                case ShellPanel.Servers: model.IsServerPanelOpen = false; break;
                case ShellPanel.Settings:
                case ShellPanel.Catalog: model.ReturnToServer(); break;
            }
            args.Handled = true;
            if (model.UnsavedChanges.IsOpen || (panel == ShellPanel.Servers && model.IsHeaderWorkspaceOpen)) return;
            _panelOpeners.Remove(panel, out var recorded);
            var opener = CanRestoreFocus(recorded) ? recorded : PanelOpeners(panel).FirstOrDefault(CanRestoreFocus);
            opener?.Focus();
            return;
        }

        if (model.IsDiscoveryOpen)
        {
            if (DiscoveryView?.DismissReport() != true) DismissDiscovery();
        }
        else if (model.ShowDirectMessagesWorkspace || model.IsNewsOpen || model.ShowVoiceRoomWorkspace)
        {
            var opener = model.ShowDirectMessagesWorkspace ? DirectMessagesButton :
                model.IsNewsOpen ? NewsButton : null;
            model.ReturnToServer();
            if (CanRestoreFocus(opener)) opener!.Focus();
        }
        else return;
        args.Handled = true;
    }

    private bool IsPanelOpen(ShellPanel panel)
    {
        return panel switch
        {
            ShellPanel.Settings => _viewModel?.IsSettingsOpen == true,
            ShellPanel.Catalog => _viewModel?.IsCatalogOpen == true,
            ShellPanel.Servers => _viewModel?.IsServerPanelOpen == true,
            _ => false
        };
    }

    private Control? PanelControl(ShellPanel panel)
    {
        return panel switch
        {
            ShellPanel.Settings => this.FindControl<Control>("SettingsPanel"),
            ShellPanel.Catalog => CatalogPanel,
            ShellPanel.Servers => this.FindControl<Control>("ServerPanel"),
            _ => null
        };
    }

    private IEnumerable<Control> PanelOpeners(ShellPanel panel)
    {
        string[] names = panel switch
        {
            ShellPanel.Settings => ["SettingsToggle", "FooterAudioToggle"],
            ShellPanel.Catalog => ["CatalogButton"],
            ShellPanel.Servers => ["AddServerButton", "ServerTabsAnchor", "WelcomeServersToggle"],
            _ => []
        };
        return names.Select(this.FindControl<Control>).OfType<Control>();
    }

    private bool CanRestoreFocus(Control? control)
    {
        return control is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true }
               && ReferenceEquals(GetTopLevel(control), this);
    }

    private void ApplyServerDecoration()
    {
        var appearance = _viewModel?.EnableServerDecoration == true ? _viewModel.ServerAppearance : null;
        var accentColor = _viewModel?.SelectedTheme.IsDark == true
            ? appearance?.DarkAccentColor
            : appearance?.LightAccentColor;
        if (_accentApplied && _appliedAccentColor == accentColor) return;
        _accentApplied = true;
        _appliedAccentColor = accentColor;
        // Fluent's control resources alias global palette brushes statically. Project the
        // keys read by templates dynamically at this window's scope instead of mutating
        // the application-wide Fluent palette and unrelated windows.
        string[] accentKeys =
        [
            "RokatAccentBrush", "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillIndeterminate",
            "CheckBoxCheckBackgroundStrokeIndeterminate", "SliderThumbBackground", "SliderTrackValueFill",
            "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed", "ToggleButtonBackgroundChecked",
            "TextControlBorderBrushFocused", "SystemControlRevealFocusVisualBrush",
            "ComboBoxBackgroundBorderBrushFocused",
            "ComboBoxBorderBrushPressed", "RadioButtonOuterEllipseCheckedStroke", "RadioButtonOuterEllipseCheckedFill"
        ];
        string[] hoverKeys =
        [
            "RokatAccentHoverBrush", "CheckBoxCheckBackgroundFillCheckedPointerOver",
            "CheckBoxCheckBackgroundFillIndeterminatePointerOver", "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
            "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver", "SliderThumbBackgroundPointerOver",
            "ToggleButtonBackgroundCheckedPointerOver", "RadioButtonOuterEllipseCheckedStrokePointerOver",
            "RadioButtonOuterEllipseCheckedFillPointerOver"
        ];
        string[] pressedKeys =
        [
            "RokatAccentPressedBrush", "CheckBoxCheckBackgroundFillCheckedPressed",
            "CheckBoxCheckBackgroundFillIndeterminatePressed", "CheckBoxCheckBackgroundStrokeIndeterminatePressed",
            "SliderThumbBackgroundPressed", "ToggleButtonBackgroundCheckedPressed",
            "RadioButtonOuterEllipseCheckedStrokePressed", "RadioButtonOuterEllipseCheckedFillPressed"
        ];
        string[] foregroundKeys =
        [
            "RokatAccentForegroundBrush", "CheckBoxCheckGlyphForegroundChecked",
            "CheckBoxCheckGlyphForegroundCheckedPointerOver",
            "CheckBoxCheckGlyphForegroundCheckedPressed", "CheckBoxCheckGlyphForegroundIndeterminate",
            "CheckBoxCheckGlyphForegroundIndeterminatePointerOver", "CheckBoxCheckGlyphForegroundIndeterminatePressed",
            "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver",
            "ToggleButtonForegroundCheckedPressed",
            "RadioButtonCheckGlyphFill", "RadioButtonCheckGlyphFillPointerOver", "RadioButtonCheckGlyphFillPressed"
        ];
        string[] selectedKeys =
        [
            "RokatSelectedBrush", "SystemControlHighlightListAccentLowBrush", "ComboBoxItemBackgroundSelected"
        ];
        string[] selectedHoverKeys =
            ["SystemControlHighlightListAccentMediumBrush", "ComboBoxItemBackgroundSelectedPointerOver"];
        string[] selectedPressedKeys =
            ["SystemControlHighlightListAccentHighBrush", "ComboBoxItemBackgroundSelectedPressed"];
        string[][] projectedKeys =
        [
            accentKeys, hoverKeys, pressedKeys, foregroundKeys, selectedKeys, selectedHoverKeys,
            selectedPressedKeys, ["RokatHoverBrush", "RokatClearBrush"]
        ];
        if (!ServerAccentPalette.TryCreate(accentColor, out var palette))
        {
            foreach (var group in projectedKeys)
                foreach (var key in group)
                    Resources.Remove(key);
            return;
        }

        var accent = Color.Parse(palette!.AccentColor);
        Project(accentKeys, new SolidColorBrush(accent));
        Project(hoverKeys, new SolidColorBrush(Color.Parse(palette.HoverColor)));
        Project(pressedKeys, new SolidColorBrush(Color.Parse(palette.PressedColor)));
        Project(foregroundKeys, new SolidColorBrush(Color.Parse(palette.ForegroundColor)));
        // Keep brush opacity at one: interpolating both color alpha and brush opacity would overshoot the intended tint.
        Project(selectedKeys, AccentWithAlpha(0.18));
        Project(selectedHoverKeys, AccentWithAlpha(0.24));
        Project(selectedPressedKeys, AccentWithAlpha(0.30));
        Resources["RokatHoverBrush"] = AccentWithAlpha(0.10);
        Resources["RokatClearBrush"] = AccentWithAlpha(0);

        return;

        SolidColorBrush AccentWithAlpha(double opacity)
        {
            return new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(accent.A * opacity), accent.R, accent.G, accent.B));
        }

        void Project(string[] keys, SolidColorBrush brush)
        {
            foreach (var key in keys) Resources[key] = brush;
        }
    }
}
