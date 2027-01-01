using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Serilog;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks overlapping actions and reports errors only to the conversation that started them.</summary>
internal sealed class DirectMessageActionRunner(
    ILogger? logger, Func<DirectConversationKey?> currentConversation, Action<string> setError,
    Action<bool> setBusy, CancellationToken lifetime)
{
    private int _pendingActions;

    public async Task<bool> RunAsync(Func<Task> action, bool showProgress = true,
        Func<bool>? canApplyError = null)
    {
        var actionConversation = currentConversation();
        if (showProgress)
        {
            setError(string.Empty);
            if (++_pendingActions == 1) setBusy(true);
        }
        try { await action(); return true; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (DirectMessageActionException exception) { if (IsCurrentConversation()) setError(exception.Message); }
        catch (AppApiException exception)
        {
            logger?.WriteSafeFailure(exception, "DirectMessageRequest");
            if (IsCurrentConversation()) setError(Strings.Get("DirectMessagesRequestError"));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            logger?.WriteSafeFailure(exception, "DirectMessageCrypto");
            if (IsCurrentConversation()) setError(Strings.Get("DirectMessagesCryptoUnavailable"));
        }
        catch (DirectMessageCryptoException exception)
        {
            logger?.WriteSafeFailure(exception, "DirectMessageCrypto");
            if (IsCurrentConversation()) setError(Strings.Get("UiActionFailed"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.WriteSafeFailure(exception, "DirectMessageStorage");
            if (IsCurrentConversation()) setError(Strings.Get("DirectMessagesStorageError"));
        }
        catch (Exception exception)
        {
            logger?.WriteSafeFailure(exception, "DirectMessageAction");
            if (IsCurrentConversation()) setError(Strings.Get("UiActionFailed"));
        }
        finally { if (showProgress && --_pendingActions == 0) setBusy(false); }
        return false;

        bool IsCurrentConversation() => currentConversation() == actionConversation && canApplyError?.Invoke() != false;
    }

}
