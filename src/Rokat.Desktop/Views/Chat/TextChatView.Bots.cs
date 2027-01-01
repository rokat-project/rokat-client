using Avalonia.Controls;
using Avalonia.Input;
using Rokat.Desktop.Infrastructure.Input;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Completes inline bot commands from the keyboard and downloads result files through their authorized endpoints.</summary>
public sealed partial class TextChatView
{
    private bool HandleBotComposerKey(object? sender, KeyEventArgs args)
    {
        if (args.Handled ||
            DataContext is not ViewModels.Chat.TextChatViewModel { IsBotCommandOpen: true } owner) return false;
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
        {
            owner.CloseBotCommandsCommand.Execute(null);
            args.Handled = true;
            return true;
        }
        if (args.KeyModifiers != KeyModifiers.None || args.Key is not (Key.Tab or Key.Down) ||
            !owner.ShowBotCommandChoices || owner.BotCommandChoices.Count == 0) return false;
        owner.ChooseBotCommandCommand.Execute(owner.BotCommandChoices[0]);
        if (sender is TextBox composer)
            composer.SelectionStart = composer.SelectionEnd = composer.CaretIndex = composer.Text?.Length ?? 0;

        args.Handled = true;
        return true;
    }

    internal async Task DownloadBotFileAsync(FileAttachmentDto attachment, Guid? privateResultId,
        CancellationToken cancellationToken)
    {
        if (DataContext is not ViewModels.Chat.TextChatViewModel owner) return;
        if (privateResultId is not { } resultId)
        {
            await DownloadAttachmentAsync(owner, attachment, cancellationToken, true);
            return;
        }

        if (!owner.IsBotMessageFileAvailable(resultId, attachment))
            throw new OperationCanceledException(cancellationToken);

        var row = owner.Downloads.StartBotDownload(resultId, attachment,
            (progress, token) => _downloads.SaveAsync(attachment.FileName,
                (stream, writeToken) => owner.ReadBotMessageFileAsync(resultId, attachment, stream, progress, writeToken), token),
            owner.SelectedSummary?.Id, cancellationToken);
        await row.Operation.WaitAsync();
        if (row.Operation.SavedPath is not null) owner.ReportDownloadSaved();
        else throw row.Operation.Failure ?? new OperationCanceledException(cancellationToken);
    }
}
