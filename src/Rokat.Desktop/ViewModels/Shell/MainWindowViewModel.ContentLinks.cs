using System.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes in-client content references to already connected profile sessions without external activation.</summary>
public sealed partial class MainWindowViewModel
{
    private long _contentLinkNavigationGeneration;
    private CancellationTokenSource? _contentLinkNavigationCancellation;

    public Task<bool> NavigateContentLinkAsync(ContentLink link) =>
        NavigateContentLinkAsync(link, BeginContentLinkNavigation(), _lifetime.Token);

    private long BeginContentLinkNavigation()
    {
        CancelContentLinkNavigation();
        return ++_contentLinkNavigationGeneration;
    }

    private void InvalidateContentLinkNavigation()
    {
        _contentLinkNavigationGeneration++;
        CancelContentLinkNavigation();
    }

    private void CancelContentLinkNavigation()
    {
        if (_contentLinkNavigationCancellation is not { } navigation) return;
        navigation.Cancel();
        UnsavedChanges.CancelFor(navigation);
    }

    /// <summary>Keep settings intact until the chat has committed its subscription and located the target.</summary>
    private async Task<bool> TryNavigateChatAsync(Func<ConfirmNavigation, Task<bool>> navigate, Func<bool> isCurrent,
        CancellationTokenSource navigation, bool fromNotification = false)
    {
        AdministrationViewModel? administration = null;
        INotifyPropertyChanged? editor = null;
        Func<bool>? matchesAdministration = null;
        Func<bool>? matchesEditor = null;
        var approved = false;
        try
        {
            if (!await navigate(ConfirmAsync) || !approved || !isCurrent() ||
                matchesAdministration?.Invoke() == false || matchesEditor?.Invoke() == false ||
                administration?.WaitForSavesAsync().IsCompleted == false || !WaitForEditorSavesAsync().IsCompleted ||
                IsSettingsOpen && !WaitForSettingsSavesAsync().IsCompleted) return false;
        }
        finally
        {
            PropertyChanged -= OnWorkspaceChanged;
            if (administration is not null) administration.PropertyChanged -= OnWorkspaceChanged;
            if (editor is not null) editor.PropertyChanged -= OnWorkspaceChanged;
        }

        RevealWindow();
        LeaveAdministration();
        CurrentPage = WorkspacePage.Main;
        return true;

        async Task<bool> ConfirmAsync(IReadOnlyList<ChangedSection> changes, Func<bool> current)
        {
            if (fromNotification && (changes.Count > 0 || WorkspaceChanges().Count > 0)) RevealWindow();
            if (!await ConfirmWorkspaceExitAsync(() => isCurrent() && current(), changes, owner: navigation)) return false;
            approved = true;
            // Edits made while the server prepares a topic are outside the user's previous confirmation.
            PropertyChanged += OnWorkspaceChanged;
            if (IsAdministrationOpen || _editors.ReturnToAdministration) administration = Administration;
            matchesAdministration = administration?.CaptureEditGuard();
            if (administration is not null) administration.PropertyChanged += OnWorkspaceChanged;
            editor = AdministrationTarget as INotifyPropertyChanged;
            matchesEditor = editor switch
            {
                AdminChannelViewModel channel => channel.CaptureEditGuard(),
                AdminUserViewModel user => user.CaptureEditGuard(),
                MemberModerationViewModel member => member.CaptureEditGuard(),
                _ => null
            };
            if (editor is not null) editor.PropertyChanged += OnWorkspaceChanged;
            return true;
        }

        void RevealWindow()
        {
            if (!fromNotification) return;
            fromNotification = false;
            _shellMessenger.Send(new ShowDesktopWindowRequest());
        }

        void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (ReferenceEquals(sender, editor) && matchesEditor?.Invoke() == false ||
                args.PropertyName == nameof(AdministrationViewModel.HasUnsavedFormChanges) && matchesAdministration?.Invoke() == false ||
                args.PropertyName is nameof(CurrentPage) or nameof(IsAdministrationOpen) or nameof(AdministrationTarget) ||
                IsSettingsOpen && args.PropertyName is nameof(HasProfileDraft) or nameof(HasGameDraft))
                navigation.Cancel();
        }
    }

    private async Task<bool> NavigateContentLinkAsync(ContentLink link, long request, CancellationToken cancellationToken)
    {
        if (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
            request != _contentLinkNavigationGeneration) return false;
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = navigation.Token;
        var previousCancellation = _contentLinkNavigationCancellation;
        _contentLinkNavigationCancellation = navigation;
        previousCancellation?.Cancel();
        var sourceChat = Chat;
        try
        {
            var expectedContext = ActiveContext;
            var entry = Contexts.FirstOrDefault(item => item.IsConnected && item.ServerAddress == link.ServerAddress);
            var chat = entry is null
                ? Chat?.ServerAddress == link.ServerAddress ? Chat : null
                : ChatFor(entry.Context);
            if (chat is null)
            {
                ShowContentLinkUnavailable(sourceChat, true);
                return false;
            }

            sourceChat?.BeginMessageNavigation(navigation);

            bool IsCurrent()
            {
                return !_lifetime.IsCancellationRequested && !token.IsCancellationRequested &&
                       request == _contentLinkNavigationGeneration &&
                       ReferenceEquals(ActiveContext, expectedContext) && (entry is null || entry.IsConnected);
            }

            try
            {
                // Resolve the channel type and rights from the server, never from a link label or stale navigation item.
                var accessToken = entry?.Context.SessionToken;
                if (accessToken is null && entry is not null)
                {
                    ShowContentLinkUnavailable(sourceChat, true);
                    return false;
                }

                if (entry is not null)
                {
                    var snapshot = await _apis.Text.GetBootstrapAsync(link.ServerAddress, accessToken!, token);
                    if (!IsCurrent()) return false;
                    if (snapshot.InstanceId != entry.InstanceId || snapshot.UserId != entry.UserId)
                        throw new AppApiException(AppApiError.InvalidResponse);
                    var target = snapshot.Channels.FirstOrDefault(item => item.Id == (link.ForumId ?? link.ChannelId) &&
                                                                          item.CanRead);
                    if (target is null || target.Type == ChannelType.Category)
                    {
                        ShowContentLinkUnavailable(sourceChat);
                        return false;
                    }

                    if (target is { Type: ChannelType.Voice, IsTemporary: false })
                    {
                        if (link.ForumId.HasValue || link.MessageId.HasValue || target.IsArchived || target.IsAfk ||
                            !target.Permissions.HasFlag(ChannelPermission.Connect) || Voice is null)
                        {
                            ShowContentLinkUnavailable(sourceChat);
                            return false;
                        }

                        if (!await TryLeaveWorkspaceAsync(IsCurrent)) return false;
                        expectedContext = entry;
                        SelectContext(entry);
                        if (!IsCurrent()) return false;
                        OpenVoiceRoomWorkspace(target.Id);
                        return await JoinVoiceChannelCoreAsync(target, token) && IsCurrent();
                    }
                }

                var opened = await TryNavigateChatAsync(confirm => chat.NavigateContentLinkAsync(link, token, confirm),
                    IsCurrent, navigation);
                if (!IsCurrent()) return false;
                if (!opened)
                {
                    if (!ReferenceEquals(sourceChat, chat)) ShowContentLinkUnavailable(sourceChat);
                    return false;
                }

                if (entry is not null) SelectContext(entry);
                SelectedVoiceRoom = null;
                return true;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested ||
                                                     token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception)
            {
                if (IsCurrent()) ShowContentLinkUnavailable(sourceChat);
                return false;
            }
        }
        finally
        {
            sourceChat?.EndMessageNavigation(navigation);
            if (ReferenceEquals(_contentLinkNavigationCancellation, navigation))
                _contentLinkNavigationCancellation = null;
        }
    }

    private void ShowContentLinkUnavailable(Chat.TextChatViewModel? chat, bool serverUnavailable = false)
    {
        if (chat is not null) chat.ShowContentLinkUnavailable(serverUnavailable);
        else
            SetConnectionStatus(() => TextValue.Resource(serverUnavailable
                ? "ContentLinkServerUnavailable"
                : "ContentLinkUnavailable"));
    }
}
