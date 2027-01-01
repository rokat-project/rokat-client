using System.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes safe moderation notices and journal links to the active server administration workspace.</summary>
public sealed partial class MainWindowViewModel
{
    private void RegisterAutoModMessages()
    {
        _chatNavigationMessenger.Register<MainWindowViewModel, OpenAutoModEventRequest>(this,
            static (shell, request) => _ = shell.OnOpenAutoModEventRequestedAsync(request));
        _chatNavigationMessenger.Register<MainWindowViewModel, OpenAutoModWordRequest>(this,
            static (shell, request) => _ = shell.OnOpenAutoModWordRequestedAsync(request));
        _chatNavigationMessenger.Register<MainWindowViewModel, AutoModNoticeReceived>(this,
            static (shell, message) => shell.OnAutoModNoticeReceived(message));
        _chatNavigationMessenger.Register<MainWindowViewModel, AutoModSourceAccessInvalidated>(this,
            static (shell, message) => shell.OnAutoModSourceAccessInvalidated(message));
    }

    private void OnAutoModSourceAccessInvalidated(AutoModSourceAccessInvalidated message)
    {
        if (ResolveChatRequest(message.Source) is { } chat && ReferenceEquals(Chat, chat))
            Administration?.AutoModeration?.InvalidateSourceAccess();
    }

    private void OnAutoModNoticeReceived(AutoModNoticeReceived message)
    {
        if (ResolveChatRequest(message.Source) is { } chat && ReferenceEquals(Chat, chat))
            Administration?.AutoModeration?.HandleRealtimeNotice();
    }

    private async Task OnOpenAutoModEventRequestedAsync(OpenAutoModEventRequest request)
    {
        if (ResolveChatRequest(request.Source) is not { CanViewAutoModJournal: true } chat) return;
        try
        {
            if (await OpenModerationWorkspaceAsync(chat) is { } moderation)
                await moderation.OpenEventByIdAsync(request.EventId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "OpenAutoModEvent");
        }
    }

    private async Task OnOpenAutoModWordRequestedAsync(OpenAutoModWordRequest request)
    {
        if (ResolveChatRequest(request.Source) is not { CanAddAutoModWord: true } chat) return;
        try
        {
            if (await OpenModerationWorkspaceAsync(chat) is { } moderation) moderation.BeginKeywordDraft(request.Text);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "OpenAutoModKeywordDraft");
        }
    }

    private async Task<Administration.AutoModerationViewModel?> OpenModerationWorkspaceAsync(TextChatViewModel chat)
    {
        if (UnsavedChanges.IsOpen || !ReferenceEquals(Chat, chat) || !CanOpenAdministration) return null;
        if (IsSettingsOpen && !await TryLeaveWorkspaceAsync(() => ReferenceEquals(Chat, chat) && CanOpenAdministration))
            return null;
        OpenAdministration();
        if (!IsAdministrationOpen || Administration is not { } admin || _adminSession is not { } lifetime)
            return null;
        var token = lifetime.Token;
        var revision = _administrationOpenRevision;

        await WaitForAdministrationWorkspaceAsync(admin, () => admin.IsBusy, token);
        if (!IsCurrent()) return null;
        admin.SelectedSection = admin.Sections.FirstOrDefault(section => section.Id == "automod");
        await WaitForAdministrationWorkspaceAsync(admin, () => admin.IsBusy, token);
        if (!IsCurrent() || admin.AutoModeration is not { } moderation) return null;
        await WaitForAdministrationWorkspaceAsync(moderation, () => moderation.Busy, token);
        return IsCurrent() ? moderation : null;

        bool IsCurrent()
        {
            return !token.IsCancellationRequested && IsAdministrationOpen && admin.CanNavigateFromNotification &&
                   _administrationOpenRevision == revision && ReferenceEquals(Chat, chat) &&
                   chat.CanViewAutoModJournal &&
                   ReferenceEquals(Administration, admin) && admin.Client.CanOpenSection("automod");
        }
    }

    private static async Task WaitForAdministrationWorkspaceAsync(INotifyPropertyChanged model, Func<bool> busy,
        CancellationToken token)
    {
        if (!busy()) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        model.PropertyChanged += OnChanged;
        await using var cancellation = token.Register(() => ready.TrySetCanceled(token));
        try
        {
            if (!busy()) ready.TrySetResult();
            await ready.Task;
        }
        finally
        {
            model.PropertyChanged -= OnChanged;
        }
        return;

        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!busy()) ready.TrySetResult();
        }
    }
}
