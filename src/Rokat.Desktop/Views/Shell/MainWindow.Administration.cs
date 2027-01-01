using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lucide.Avalonia;
using Rokat.Client.Core.Media;
using Rokat.Desktop.Converters;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Builds administrator context menus from the clicked server, user or channel without relying on a detached popup data context.</summary>
public sealed partial class MainWindow
{
    private int _memberMenuRevision;
    private ContextMenu? _pointerMenu;

    private static LucideIcon MenuIcon(LucideIconKind kind)
    {
        return new LucideIcon { Kind = kind, Size = 16 };
    }

    private static LucideIconKind ChannelMenuIcon(ChannelType type)
    {
        return type switch
        {
            ChannelType.Voice => LucideIconKind.Volume2,
            ChannelType.Category => LucideIconKind.Folder,
            ChannelType.Forum => LucideIconKind.MessagesSquare,
            ChannelType.ForumPost => LucideIconKind.MessageSquare,
            _ => LucideIconKind.Hash
        };
    }

    private static LucideIconKind CreateChannelMenuIcon(ChannelType type)
    {
        return type switch
        {
            ChannelType.Voice => LucideIconKind.AudioLines,
            ChannelType.Category => LucideIconKind.FolderPlus,
            ChannelType.Forum => LucideIconKind.MessagesSquare,
            _ => LucideIconKind.MessageSquarePlus
        };
    }

    private static MenuItem AdminItem(string resourceKey, LucideIconKind icon, bool availableToEveryone, Func<Task> execute)
    {
        var item = MenuAction(resourceKey, icon, execute);
        MarkAdminMenuItem(item, availableToEveryone);
        return item;
    }

    private static void MarkAdminMenuItem(MenuItem item, bool availableToEveryone)
    {
        item.Classes.Add("adminMenuItem");
        item.Classes.Set("adminAction", !availableToEveryone);
    }

    private static MenuItem MenuAction(string resourceKey, LucideIconKind icon, Func<Task> execute)
    {
        var item = new MenuItem { Header = Localization.Strings.Get(resourceKey), Icon = MenuIcon(icon) };
        item.Click += async (_, args) =>
        {
            args.Handled = true;
            await execute();
        };
        return item;
    }

    private static void SeparateAdminActions(ContextMenu menu)
    {
        if (menu.Items.Count > 0 && !menu.Items.OfType<MenuItem>().Any(item => item.Classes.Contains("adminMenuItem")))
            menu.Items.Add(new Separator());
    }

    private static void SeparateParticipantMenuSection(ContextMenu menu)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not Separator)
            menu.Items.Add(new Separator());
    }

    private void OnServerMenuClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control anchor || _viewModel is not { } model) return;
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var information = new MenuItem
        {
            Header = Localization.Strings.Get("ServerAbout"),
            Icon = MenuIcon(LucideIconKind.Info),
            Command = model.OpenServerInformationCommand
        };
        menu.Items.Add(information);
        if (model.CanCreateTemporaryRooms)
            menu.Items.Add(new MenuItem
            {
                Header = Localization.Strings.Get("CreateTemporaryRoom"),
                Icon = MenuIcon(LucideIconKind.AlarmClockPlus),
                Command = model.OpenTemporaryRoomFormCommand
            });
        if (model.CanOpenAdministration)
        {
            SeparateAdminActions(menu);
            var administration = new MenuItem
            {
                Header = Localization.Strings.Get("UiServerSettings"),
                Icon = MenuIcon(LucideIconKind.Settings),
                Command = model.OpenAdministrationCommand
            };
            MarkAdminMenuItem(administration, model.EveryoneServerPermissions.HasFlag(ChannelPermission.OpenAdminPanel));
            menu.Items.Add(administration);
        }

        if (model.HasAdminAccess || model.CanManageChannels)
        {
            SeparateAdminActions(menu);
            if (model.HasAdminAccess) AddCreateChannelItems(menu, model, includeAnnouncementChannel: true);
            else
                foreach (var type in new[]
                             { ChannelType.Text, ChannelType.Voice, ChannelType.Forum, ChannelType.Category })
                {
                    menu.Items.Add(AdminItem("ContextAdminCreate" + type, CreateChannelMenuIcon(type),
                        model.EveryoneServerPermissions.HasFlag(ChannelPermission.ManageChannels),
                        () => model.OpenProfileChannelAsync(null, type)));
                    if (type == ChannelType.Text && model.CanCreateAnnouncementChannel)
                        menu.Items.Add(CreateAnnouncementChannelItem(model));
                }
        }

        AddChannelCatalog(menu, model);
        anchor.ContextMenu = menu;
        menu.Open(anchor);
        args.Handled = true;
    }

    private void OnAdminTargetPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_viewModel is not { } model || args.Source is not Visual visual ||
            !args.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        var anchor = visual.GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(item => item.Tag is "ChannelTarget" or "ChannelGroupTarget");
        if (anchor is null) return;
        _pointerMenu?.Close();
        args.Handled = true;
        var channel = anchor.DataContext switch
        {
            ChatChannelItem item => item.Summary,
            Models.Voice.VoiceChannelItem item => item.Summary,
            _ => null
        };
        _ = ShowAdminChannelMenuAsync(anchor, model, channel, args.GetPosition(this));
    }

    private void OnMemberContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (_viewModel is not { } model || args.Source is not Visual visual) return;
        var anchor = visual.GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(item => item.Tag is "ProfileTarget");
        if (anchor is null) return;
        var (userId, displayName, integrationProfile) = anchor.DataContext switch
        {
            MemberCardItem member => (member.UserId, member.DisplayName, member.IsBot),
            ChatMessageItem message => (message.Message.AuthorId, message.AuthorDisplayName,
                message.Message.IsBot || message.Message.IsWebhook),
            Models.Voice.VoiceParticipantItem participant => (participant.UserId, participant.DisplayName, participant.IsBot),
            Models.Voice.VoiceChannelMemberItem participant => (participant.UserId, participant.DisplayName, participant.IsBot),
            _ => (Guid.Empty, string.Empty, false)
        };
        if (userId == Guid.Empty) return;
        _memberMenuRevision++;
        _pointerMenu?.Close();
        var position = args.TryGetPosition(this, out var pointer)
            ? pointer
            : anchor.TranslatePoint(new Point(0, Math.Max(0, anchor.Bounds.Height - 1)), this) ?? default;
        args.Handled = ShowMemberMenu(anchor, model, userId, displayName, integrationProfile, position);
    }

    internal bool ShowAdministrationParticipantMenu(Control anchor,
        ViewModels.Administration.AdministrationParticipantsViewModel participants, AdministrationParticipantItem participant)
    {
        if (_viewModel is not { ActiveContext: { IsConnected: true } owner, Administration: { } workspace } model ||
            !IsCurrentRow() || participant.ProfileId == Guid.Empty ||
            anchor.TranslatePoint(new Point(0, Math.Max(0, anchor.Bounds.Height - 1)), this) is not { } position)
            return false;

        _memberMenuRevision++;
        _pointerMenu?.Close();
        return ShowMemberMenu(anchor, model, participant.ProfileId, participant.DisplayName, false, position, IsCurrentRow);

        bool IsCurrentRow() => ReferenceEquals(_viewModel, model) && model.IsAdministrationOpen &&
                               ReferenceEquals(owner, model.ActiveContext) && owner.IsConnected &&
                               ReferenceEquals(workspace, model.Administration) && workspace.ShowParticipants &&
                               ReferenceEquals(workspace.ParticipantsPanel, participants) &&
                               ReferenceEquals(anchor.DataContext, participant) && anchor.IsEffectivelyVisible &&
                               anchor.IsAttachedToVisualTree() && participants.ContainsVisibleParticipant(participant);
    }

    private bool ShowMemberMenu(Control anchor, ViewModels.Shell.MainWindowViewModel model, Guid userId, string displayName,
        bool integrationProfile, Point position, Func<bool>? isAdministrationRowCurrent = null)
    {
        var fromAdministration = isAdministrationRowCurrent is not null;
        var menu = CreatePointerMenu(anchor, position, closeOnAnchorDetached: fromAdministration);
        if (!integrationProfile) AddParticipantStream(menu, anchor, model, userId, isAdministrationRowCurrent);
        AddParticipantVolume(menu, anchor, model, userId);
        // Bot administration belongs exclusively to integrations; local volume stays available.
        if (integrationProfile)
        {
            if (menu.Items.Count == 0) return false;
            OpenPointerMenu(menu);
            return true;
        }

        var channelId = anchor.DataContext switch
        {
            Models.Voice.VoiceChannelMemberItem member => member.ChannelId,
            Models.Voice.VoiceParticipantItem => model.Voice?.CurrentVoiceChannelId,
            _ => null
        };
        var context = model.ActiveContext;
        var administration = model.Administration;
        var quickActionCount = 0;
        if (!integrationProfile && context is { IsConnected: true } && userId != context.UserId)
        {
            var voice = model.Voice;
            if (voice is { IsMediaConnected: true, IsAfk: false, CurrentVoiceChannelId: { } voiceChannelId } &&
                voice.CurrentVoiceServer == context.Key)
            {
                menu.Items.Insert(quickActionCount++, MenuAction("QuickNotificationInviteVoice", LucideIconKind.Volume2,
                    () => ForCurrentParticipantRowAsync(isAdministrationRowCurrent,
                        () => model.SendQuickVoiceInvitationAsync(context, userId, voiceChannelId))));
            }


        }

        if (model.DirectMessages is not null && context is { IsConnected: true, Context: var server } &&
            userId != server.UserId)
            menu.Items.Insert(quickActionCount, MenuAction("DirectMessagesWrite", LucideIconKind.MessageSquare,
                () => model.OpenDirectMessagesAsync(server, userId, displayName, isAdministrationRowCurrent)));

        if (model.CanViewParticipantDiagnostics)
        {
            SeparateAdminActions(menu);
            menu.Items.Add(AdminItem("UserAdminTechnicalInfo", LucideIconKind.Info,
                AdministrationAccessPolicy.CanOpen("diagnostics", model.EveryoneServerPermissions),
                () => OpenParticipantTechnicalInfoAsync(anchor, model, userId, displayName, fromAdministration,
                    () => ReferenceEquals(context, model.ActiveContext) &&
                          ReferenceEquals(administration, model.Administration) &&
                          isAdministrationRowCurrent?.Invoke() != false &&
                          model.CanViewParticipantDiagnostics)));
        }

        if (model.CanManageServerRoles)
        {
            SeparateAdminActions(menu);
            menu.Items.Add(AdminItem("UserAdminRoles", LucideIconKind.BadgeCheck,
                AdministrationAccessPolicy.CanOpen("roles", model.EveryoneServerPermissions),
                () => ForCurrentParticipantRowAsync(isAdministrationRowCurrent,
                    () => model.OpenAdminUserAsync(userId, displayName, "roles", fromAdministration))));
        }

        if (!model.HasAdminAccess)
        {
            var openWhenReady = menu.Items.Count == 0;
            switch (openWhenReady)
            {
                case true when context is not { IsConnected: true } || userId == context.UserId:
                    if (!fromAdministration) return false;
                    menu.Items.Add(MemberMenuInformation(Localization.Strings.Get("AdminParticipantNoActions")));
                    OpenPointerMenu(menu);
                    return true;
                case false:
                    OpenPointerMenu(menu);
                    break;
            }
            _ = AddMemberModerationItemsAsync(anchor, menu, model, userId, displayName, openWhenReady,
                true, isAdministrationRowCurrent);
            if (model.CanModerateMemberVoice(channelId))
                _ = AddUserVoiceActionsAsync(menu, model, userId, displayName, channelId, openWhenReady,
                    isAdministrationRowCurrent);
            return true;
        }

        AddAdminModerationActions();
        if (menu.Items.Count == 0) return false;

        OpenPointerMenu(menu);
        _ = AddMemberModerationItemsAsync(anchor, menu, model, userId, displayName, false, false, isAdministrationRowCurrent);
        _ = AddUserVoiceActionsAsync(menu, model, userId, displayName, channelId, false,
            isAdministrationRowCurrent);

        return true;

        void AddAdminModerationActions()
        {
            // Access can be revoked by a background refresh while the menu is being built.
            if (!model.HasAdminAccess) return;
            SeparateAdminActions(menu);
            menu.Items.Add(CreateMemberBanItem(menu, model, userId, "UserAdminBan",
                model.EveryoneServerPermissions.HasFlag(ChannelPermission.BanMembers), isAdministrationRowCurrent,
                () => OpenAdminActionAsync("ban")));
            menu.Items.Add(AdminItem("UserAdminKick", LucideIconKind.UserRoundMinus,
                model.EveryoneServerPermissions.HasFlag(ChannelPermission.KickMembers),
                () => ForCurrentParticipantRowAsync(isAdministrationRowCurrent, () => OpenAdminActionAsync("kick"))));
        }

        Task OpenAdminActionAsync(string action) => ReferenceEquals(administration, model.Administration)
            ? model.OpenAdminUserAsync(userId, displayName, action, fromAdministration)
            : Task.CompletedTask;
    }

    private static Task ForCurrentParticipantRowAsync(Func<bool>? isCurrentRow, Func<Task> action) =>
        isCurrentRow?.Invoke() == false ? Task.CompletedTask : action();

    private Task OpenParticipantTechnicalInfoAsync(Control anchor, ViewModels.Shell.MainWindowViewModel model, Guid userId,
        string displayName, bool returnToAdministration, Func<bool> isCurrentContext)
    {
        if (!isCurrentContext()) return Task.CompletedTask;
        _contextAdministrationOpener = anchor.GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(CanRestoreFocus);
        return model.OpenAdminUserAsync(userId, displayName, "diagnostics", returnToAdministration);
    }

    private static void AddParticipantStream(ContextMenu menu, Control anchor, ViewModels.Shell.MainWindowViewModel model,
        Guid userId, Func<bool>? isAdministrationRowCurrent)
    {
        var participant = anchor.DataContext as Models.Voice.VoiceChannelMemberItem ?? FindParticipantInCurrentRoom();
        if (participant?.IsLive != true) return;
        if (isAdministrationRowCurrent is not null)
        {
            var command = model.WatchParticipantStreamCommand;
            var action = MenuAction("VideoWatchStream", participant.IsCameraOnly ? LucideIconKind.Video : LucideIconKind.MonitorPlay,
                async () =>
                {
                    if (!isAdministrationRowCurrent() || FindParticipantInCurrentRoom() is not { IsLive: true } current ||
                        model.Voice?.CurrentVoiceServer != model.ActiveContext?.Key || !command.CanExecute(current)) return;
                    if (!await model.ConfirmWorkspaceExitAsync(isAdministrationRowCurrent) ||
                        !isAdministrationRowCurrent() || !command.CanExecute(current)) return;
                    model.LeaveAdministration();
                    await command.ExecuteAsync(current);
                });
            action.IsEnabled = command.CanExecute(participant);
            menu.Items.Add(action);
            return;
        }

        menu.Items.Add(new MenuItem
        {
            Header = Localization.Strings.Get("VideoWatchStream"),
            Icon = MenuIcon(participant.IsCameraOnly ? LucideIconKind.Video : LucideIconKind.MonitorPlay),
            Command = model.WatchParticipantStreamCommand,
            CommandParameter = participant
        });
        return;

        Models.Voice.VoiceChannelMemberItem? FindParticipantInCurrentRoom() => model.VoiceNavigationChannels
            .Where(room => room.Summary.Id == model.Voice?.CurrentVoiceChannelId)
            .SelectMany(room => room.Participants).FirstOrDefault(item => item.UserId == userId);
    }

    private async Task AddMemberModerationItemsAsync(Control anchor, ContextMenu menu, ViewModels.Shell.MainWindowViewModel model,
        Guid userId, string displayName, bool openWhenReady, bool includeKickAndBan, Func<bool>? isAdministrationRowCurrent)
    {
        var revision = _memberMenuRevision;
        var context = await model.GetMemberModerationContextAsync(userId);
        if (context is null || revision != _memberMenuRevision || !anchor.IsAttachedToVisualTree() ||
            !ReferenceEquals(_viewModel, model) || isAdministrationRowCurrent?.Invoke() == false ||
            (!openWhenReady && !menu.IsOpen)) return;
        var everyone = model.EveryoneServerPermissions;
        var actions = new List<(string Label, LucideIconKind Icon, string Action, bool AvailableToEveryone)>();
        if (context.Permissions.HasFlag(ChannelPermission.ModerateMembers))
        {
            var timeout = await model.GetMemberTimeoutAsync(userId);
            if (revision != _memberMenuRevision || !anchor.IsAttachedToVisualTree() ||
                !ReferenceEquals(_viewModel, model) || isAdministrationRowCurrent?.Invoke() == false ||
                (!openWhenReady && !menu.IsOpen)) return;
            actions.Add((timeout?.ExpiresAt is not null ? "MemberTimeoutRemove" : "PermissionModerateMembers",
                LucideIconKind.Timer, "timeout", everyone.HasFlag(ChannelPermission.ModerateMembers)));
        }
        if (context.Permissions.HasFlag(ChannelPermission.RemoveMembers))
            actions.Add(("MemberRemoveTitle", LucideIconKind.UserRoundX, "remove",
                everyone.HasFlag(ChannelPermission.OpenAdminPanel | ChannelPermission.RemoveMembers)));
        if (includeKickAndBan)
        {
            if (context.Permissions.HasFlag(ChannelPermission.KickMembers))
                actions.Add(("PermissionKickMembers", LucideIconKind.UserRoundMinus, "kick",
                    everyone.HasFlag(ChannelPermission.KickMembers)));
            if (context.Permissions.HasFlag(ChannelPermission.BanMembers))
                actions.Add(("PermissionBanMembers", LucideIconKind.Ban, "ban",
                    everyone.HasFlag(ChannelPermission.BanMembers)));
        }

        if (context.VoiceRooms.Any(room =>
                room.CanMove && context.Destinations.Any(destination => destination.ChannelId != room.ChannelId)))
            actions.Add(("PermissionMoveMembers", LucideIconKind.ArrowRightLeft, "move", context.VoiceRooms.Any(room =>
                room.CanMove && EveryoneCanModerateRoom(room.ChannelId, ChannelPermission.MoveMembers) &&
                context.Destinations.Any(destination => destination.ChannelId != room.ChannelId &&
                    EveryoneCanModerateRoom(destination.ChannelId, ChannelPermission.MoveMembers)))));
        if (actions.Count > 0) SeparateParticipantMenuSection(menu);
        foreach (var (label, icon, action, availableToEveryone) in actions)
        {
            menu.Items.Add(action == "ban"
                ? CreateMemberBanItem(menu, model, userId, label, availableToEveryone, isAdministrationRowCurrent,
                    OpenEditorAsync)
                : AdminItem(label, icon, availableToEveryone,
                    () => ForCurrentParticipantRowAsync(isAdministrationRowCurrent, OpenEditorAsync)));
            continue;

            Task OpenEditorAsync() => model.OpenMemberModerationAsync(userId, displayName, action,
                isAdministrationRowCurrent is not null);
        }
        if (openWhenReady && menu.Items.Count > 0) OpenPointerMenu(menu);

        return;

        bool EveryoneCanModerateRoom(Guid channelId, ChannelPermission permission) =>
            model.Chat?.GetEveryoneChannelPermissions(channelId)?.HasFlag(ChannelPermission.ViewChannel | permission) == true;
    }

    private async Task AddUserVoiceActionsAsync(ContextMenu menu, ViewModels.Shell.MainWindowViewModel model,
        Guid userId, string displayName, Guid? channelId, bool openWhenReady,
        Func<bool>? isAdministrationRowCurrent)
    {
        var revision = _memberMenuRevision;
        var owner = model.Administration;
        var loading = MemberMenuInformation(Localization.Strings.Get("UserVoiceMenuLoading"));
        menu.Items.Add(loading);
        using var cancellation = new CancellationTokenSource();

        menu.Closed += OnMenuClosed;
        try
        {
            var rooms = await model.GetMemberVoiceRoomsAsync(userId, displayName, channelId, cancellation.Token);
            if (revision != _memberMenuRevision || !ReferenceEquals(owner, model.Administration) ||
                (!openWhenReady && (!ReferenceEquals(_pointerMenu, menu) || !menu.IsOpen)) ||
                (openWhenReady && menu.IsOpen && !ReferenceEquals(_pointerMenu, menu)) ||
                isAdministrationRowCurrent?.Invoke() == false) return;
            menu.Items.Remove(loading);
            SeparateParticipantMenuSection(menu);
            if (rooms is null)
            {
                menu.Items.Add(MemberMenuInformation(Localization.Strings.Get("UserVoiceMenuLoadFailed")));
                if (openWhenReady && menu is { IsOpen: false, Items.Count: > 0 }) OpenPointerMenu(menu);
                return;
            }
            if (rooms.Count == 0) return;

            foreach (var room in rooms)
            {
                var title = string.Format(Localization.Strings.Get("UserVoiceMenuRoom"), room.ChannelName);
                if (rooms.Count == 1)
                {
                    var actions = UserVoiceActions(model, room, isAdministrationRowCurrent).ToArray();
                    if (actions.Length == 0) continue;
                    menu.Items.Add(MemberMenuInformation(title));
                    foreach (var item in actions) menu.Items.Add(item);
                }
                else
                {
                    var actions = UserVoiceActions(model, room, isAdministrationRowCurrent).ToArray();
                    if (actions.Length == 0) continue;
                    var group = new MenuItem { Header = title, Icon = MenuIcon(LucideIconKind.Volume2) };
                    foreach (var item in actions) group.Items.Add(item);
                    menu.Items.Add(group);
                }
            }
            if (openWhenReady && menu is { IsOpen: false, Items.Count: > 0 }) OpenPointerMenu(menu);
        }
        finally
        {
            menu.Closed -= OnMenuClosed;
        }
        return;

        void OnMenuClosed(object? sender, RoutedEventArgs args)
        {
            cancellation.Cancel();
        }
    }

    private static MenuItem MemberMenuInformation(string text)
    {
        var label = new TextBlock { Text = text };
        label.Classes.Add("menuHint");
        return new MenuItem { Header = label, IsEnabled = false };
    }

    private void OpenPointerMenu(ContextMenu menu)
    {
        _pointerMenu?.Close();
        _pointerMenu = menu;
        // Own the popup independently of the row so its detach policy can run.
        menu.Open(this);
    }

    private ContextMenu CreatePointerMenu(Control anchor, Point position, bool closeOnAnchorDetached = false)
    {
        // Opening a participant editor clears the admin rows synchronously. The menu can
        // still be arranged during its exit animation, so position it in the window from the start.
        var localPosition = closeOnAnchorDetached ? null : this.TranslatePoint(position, anchor);
        // Pointer placement fixes the native popup at its initial size in Avalonia. An explicit
        // click rectangle lets asynchronously loaded items resize it. It must have positive area:
        // Avalonia intersects it with the target bounds and resets empty rectangles to the origin.
        var menu = new ContextMenu
        {
            PlacementTarget = localPosition.HasValue ? anchor : this,
            Placement = PlacementMode.AnchorAndGravity,
            PlacementRect = new Rect(localPosition ?? position, new Size(1, 1)),
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight
        };

        menu.Opened += (_, _) => anchor.DetachedFromVisualTree += OnAnchorDetached;
        menu.Closed += (_, _) =>
        {
            anchor.DetachedFromVisualTree -= OnAnchorDetached;
            if (ReferenceEquals(_pointerMenu, menu)) _pointerMenu = null;
        };
        return menu;

        void OnAnchorDetached(object? sender, VisualTreeAttachmentEventArgs args)
        {
            if (closeOnAnchorDetached)
            {
                menu.Close();
                return;
            }

            var fallbackRect = new Rect(position, new Size(1, 1));
            menu.PlacementTarget = this;
            menu.PlacementRect = fallbackRect;
            // ContextMenu copies placement properties only when opening. Update the live Popup
            // before its next layout pass too; catching Open() cannot catch an arrange failure.
            if (menu.Parent is not Popup popup) return;
            popup.PlacementTarget = this;
            popup.PlacementRect = fallbackRect;
        }
    }

    private static IEnumerable<MenuItem> UserVoiceActions(ViewModels.Shell.MainWindowViewModel model, AdminUserVoiceRoom room,
        Func<bool>? isAdministrationRowCurrent)
    {
        var microphoneBlocked = VoiceAdminModerationPolicy.IsPublishingBlocked(
            AdminUserVoiceAction.BlockMicrophone, room.Restrictions);
        var cameraBlocked = VoiceAdminModerationPolicy.IsPublishingBlocked(
            AdminUserVoiceAction.BlockCamera, room.Restrictions);
        var screenBlocked = VoiceAdminModerationPolicy.IsPublishingBlocked(
            AdminUserVoiceAction.BlockScreen, room.Restrictions);
        var everyone = model.EveryoneServerPermissions;
        var everyoneInRoom = model.Chat?.GetEveryoneChannelPermissions(room.ChannelId) ?? ChannelPermission.None;
        var everyoneCanModerateRoom = AdministrationAccessPolicy.CanOpen("members", everyone) &&
                                      everyoneInRoom.HasFlag(ChannelPermission.ViewChannel);
        var actions = new List<(string Key, LucideIconKind Icon, AdminUserVoiceAction Action, bool Enabled)>
        {
            ("UserVoiceMenuDisconnect", LucideIconKind.PhoneOff,
                AdminUserVoiceAction.Disconnect, room.Connections.Count > 0),
            (microphoneBlocked ? "MemberAllowMicrophone" : "MemberMuteMicrophone",
                microphoneBlocked ? LucideIconKind.Mic : LucideIconKind.MicOff,
                AdminUserVoiceAction.BlockMicrophone, true),
            (cameraBlocked ? "UserVoiceMenuAllowCamera" : "UserVoiceMenuBlockCamera",
                cameraBlocked ? LucideIconKind.Video : LucideIconKind.VideoOff,
                AdminUserVoiceAction.BlockCamera, true),
            (screenBlocked ? "UserVoiceMenuAllowScreen" : "UserVoiceMenuBlockScreen",
                LucideIconKind.ScreenShareOff,
                AdminUserVoiceAction.BlockScreen, true)
        };
        if (room.Restrictions.Any(restriction => restriction.DenyJoin))
            actions.Add(("UserVoiceMenuAllowEntry", LucideIconKind.ShieldOff,
                AdminUserVoiceAction.AllowEntry, true));

        foreach (var (key, icon, action, enabled) in actions)
        {
            var availableToEveryone = everyoneCanModerateRoom &&
                                      VoiceAdminModerationPolicy.CanApply(action, room.Restrictions, everyoneInRoom);
            var item = AdminItem(key, icon, availableToEveryone, () => ForCurrentParticipantRowAsync(isAdministrationRowCurrent,
                () => model.ApplyAdminUserVoiceActionAsync(room, action)));
            var permissions = room.Permissions;
            var permitted = enabled && VoiceAdminModerationPolicy.CanApply(action, room.Restrictions, permissions);
            if (!permitted) continue;
            item.IsEnabled = true;
            if (action != AdminUserVoiceAction.Disconnect)
                ToolTip.SetTip(item,
                    Localization.Strings.Get("UserVoiceMenuRestrictionHint"));
            yield return item;
        }
    }

    private async Task ShowAdminChannelMenuAsync(Control anchor, ViewModels.Shell.MainWindowViewModel model, ChannelSummary? selected,
        Point pointerPosition)
    {
        var menu = CreatePointerMenu(anchor, pointerPosition);
        if (model.CreateChannelLinkCopyRequest(selected) is { } request)
        {
            var copy = new MenuItem
            {
                Header = Localization.Strings.Get("UiCopyLink"),
                Icon = MenuIcon(LucideIconKind.Link),
                Command = model.CopyChannelLinkCommand,
                CommandParameter = request
            };
            menu.Items.Add(copy);
        }

        if (selected?.IsAfk == true)
        {
            if (menu.Items.Count > 0) OpenPointerMenu(menu);
            return;
        }

        var parentId = selected is { Type: ChannelType.Category } ? selected.Id : (Guid?)null;
        var settingsLabel = selected?.Type == ChannelType.Category ? "ChannelAdminCategorySettings" : "ContextAdminChannel";
        if (selected is null || model.CanEditChannelSettings(selected))
        {
            if (selected is not null)
            {
                var settings = MenuAction(settingsLabel, LucideIconKind.SlidersHorizontal,
                    () => model.OpenProfileChannelAsync(selected, selected.Type));
                if (!selected.IsTemporary || selected.TemporaryOwnerId != model.Chat?.UserId)
                {
                    SeparateAdminActions(menu);
                    MarkAdminMenuItem(settings, model.EveryoneCanEditChannelSettings(selected));
                }

                menu.Items.Add(settings);
            }
            if (model.CanManageChannels)
            {
                SeparateAdminActions(menu);
                foreach (var type in new[]
                             { ChannelType.Text, ChannelType.Voice, ChannelType.Forum, ChannelType.Category })
                    menu.Items.Add(AdminItem("ContextAdminCreate" + type, CreateChannelMenuIcon(type),
                        model.EveryoneServerPermissions.HasFlag(ChannelPermission.ManageChannels),
                        () => model.OpenProfileChannelAsync(null, type, parentId)));
            }

            if (selected is null) AddChannelCatalog(menu, model);
            if (menu.Items.Count > 0) OpenPointerMenu(menu);
            return;
        }

        if (!model.HasAdminAccess)
        {
            if (menu.Items.Count > 0) OpenPointerMenu(menu);
            return;
        }

        var owner = model.Administration;
        var everyoneCanOpenChannels = AdministrationAccessPolicy.CanOpen("channels", model.EveryoneServerPermissions);
        SeparateAdminActions(menu);
        if (selected is not null)
            menu.Items.Add(AdminItem(settingsLabel, LucideIconKind.SlidersHorizontal, EveryoneCanOpenChannel(selected.Id),
                () => ReferenceEquals(owner, model.Administration)
                    ? model.OpenAdminChannelAsync(selected.Id, selected.Type)
                    : Task.CompletedTask));
        AddCreateChannelItems(menu, model, parentId: parentId);
        OpenPointerMenu(menu);
        var snapshot = await model.GetAdminContextSnapshotAsync();
        if (snapshot is null || !ReferenceEquals(owner, model.Administration) ||
            !ReferenceEquals(_pointerMenu, menu) || !menu.IsOpen) return;
        var channels = new MenuItem
        {
            Header = Localization.Strings.Get("ContextAdminAllChannels"),
            Icon = MenuIcon(LucideIconKind.ListTree)
        };
        MarkAdminMenuItem(channels, everyoneCanOpenChannels);
        foreach (var (channel, depth) in ChannelHierarchy.OrderManaged(snapshot.Channels.Where(item => !item.IsAfk)))
        {
            var icon = ChannelNavigationConverters.TryGetIconKind(channel.IconKey, out var customIcon)
                ? customIcon
                : channel.IsAnnouncement ? LucideIconKind.Megaphone : ChannelMenuIcon(channel.Type);
            var item = AdminItem("ContextAdminChannel", icon, EveryoneCanOpenChannel(channel.Id),
                () => ReferenceEquals(owner, model.Administration)
                    ? model.OpenAdminChannelAsync(channel.Id, channel.Type)
                    : Task.CompletedTask);
            item.Header = ChannelMenuHeader(channel.Name, depth, channel.IsArchived);
            channels.Items.Add(item);
        }

        if (channels.Items.Count > 0)
            menu.Items.Add(channels);

        return;

        bool EveryoneCanOpenChannel(Guid channelId) => everyoneCanOpenChannels &&
            model.Chat?.GetEveryoneChannelPermissions(channelId)?.HasFlag(ChannelPermission.ViewChannel) == true;
    }

    // Archived voice rooms are omitted from navigation, but remain in the authorized profile snapshot.
    private static void AddChannelCatalog(ContextMenu menu, ViewModels.Shell.MainWindowViewModel model)
    {
        if (model.Chat is not { } chat) return;
        var entries = ChannelHierarchy.Order(chat.ServerChannels.Where(channel =>
            !channel.IsTemporary && !channel.IsAfk && channel.Type != ChannelType.ForumPost &&
            model.CanEditChannelSettings(channel)));
        if (entries.Count == 0) return;

        var catalog = new MenuItem
        {
            Header = Localization.Strings.Get("ContextAdminAllChannels"),
            Icon = MenuIcon(LucideIconKind.ListTree)
        };
        MarkAdminMenuItem(catalog, model.EveryoneCanEditChannelSettings(null));
        foreach (var (channel, depth) in entries)
        {
            var icon = ChannelNavigationConverters.TryGetIconKind(channel.IconKey, out var customIcon)
                ? customIcon
                : channel.IsAnnouncement ? LucideIconKind.Megaphone : ChannelMenuIcon(channel.Type);
            var item = AdminItem("ContextAdminChannel", icon, model.EveryoneCanEditChannelSettings(channel), () =>
            {
                if (!ReferenceEquals(chat, model.Chat)) return Task.CompletedTask;
                var current = chat.ServerChannels.FirstOrDefault(entry => entry.Id == channel.Id);
                return current is null ? Task.CompletedTask : model.OpenProfileChannelAsync(current, current.Type);
            });
            item.Header = ChannelMenuHeader(channel.Name, depth, channel.IsArchived);
            catalog.Items.Add(item);
        }

        SeparateAdminActions(menu);
        menu.Items.Add(catalog);
    }

    private static Control ChannelMenuHeader(string name, int depth, bool archived)
    {
        var header = new DockPanel { Margin = new Thickness(depth * 12, 0, 0, 0), LastChildFill = true };
        if (archived)
        {
            var badge = new Border
            {
                Classes = { "channelArchiveBadge" },
                Child = new TextBlock
                {
                    Classes = { "channelArchiveBadgeText" },
                    Text = Localization.Strings.Get("ChannelArchiveBadge")
                },
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(badge, Dock.Right);
            header.Children.Add(badge);
        }
        header.Children.Add(new TextBlock { Text = name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        return header;
    }

    private static void AddCreateChannelItems(ContextMenu menu, ViewModels.Shell.MainWindowViewModel model,
        bool includeAnnouncementChannel = false, Guid? parentId = null)
    {
        var owner = model.Administration;
        foreach (var type in new[] { ChannelType.Text, ChannelType.Voice, ChannelType.Forum, ChannelType.Category })
        {
            menu.Items.Add(AdminItem("ContextAdminCreate" + type, CreateChannelMenuIcon(type),
                model.EveryoneServerPermissions.HasFlag(ChannelPermission.ManageChannels),
                () => ReferenceEquals(owner, model.Administration)
                    ? model.OpenAdminChannelAsync(null, type, initialParentId: parentId)
                    : Task.CompletedTask));
            if (includeAnnouncementChannel && type == ChannelType.Text && model.CanCreateAnnouncementChannel)
                menu.Items.Add(CreateAnnouncementChannelItem(model));
        }
    }

    private static MenuItem CreateAnnouncementChannelItem(ViewModels.Shell.MainWindowViewModel model)
    {
        var owner = model.ActiveContext;
        return AdminItem("ContextAdminCreateAnnouncement", LucideIconKind.Megaphone,
            model.EveryoneServerPermissions.HasFlag(ChannelPermission.OpenAdminPanel |
                                                    ChannelPermission.ManageChannels |
                                                    ChannelPermission.ManageServerSettings),
            () => owner is not null && ReferenceEquals(owner, model.ActiveContext)
                ? model.OpenAdminAnnouncementChannelAsync()
                : Task.CompletedTask);
    }
}
