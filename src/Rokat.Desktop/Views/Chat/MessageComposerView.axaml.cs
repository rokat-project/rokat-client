using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts the ordinary chat message editor inside its own XAML name scope.</summary>
public sealed partial class MessageComposerView : UserControl
{
    public MessageComposerView()
    {
        InitializeComponent();
        AttachmentSelectionCard.DesktopPrivacySensitive = true;
    }

    public TextBox Editor => Composer;
    internal ServerEmojiTextBox EmojiEditor => Composer;
    public Popup MentionPopupElement => MentionPopup;
    internal ListBox MentionSuggestionsList => MentionSuggestions;
    internal TextBlock MentionNoResultsText => MentionNoResults;
    internal Button EmojiButtonControl => EmojiButton;
    internal Border ReplyComposerBorder => ReplyComposer;

    private TextChatView? GetChatView()
    {
        return this.GetVisualAncestors().OfType<TextChatView>().FirstOrDefault();
    }

    private void OnPickMessageAttachments(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(PickMessageAttachmentsAsync());

    private async Task PickMessageAttachmentsAsync()
    {
        if (GetChatView()?.DataContext is not TextChatViewModel { SelectedSummary: { } channel } model) return;

        // Let the flyout close before restoring the editor as the dialog's focus origin.
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (GetChatView()?.DataContext != model || model.SelectedSummary?.Id != channel.Id || !model.CanAttachFiles) return;

        Editor.Focus();
        await model.PickMessageAttachmentsCommand.ExecuteAsync(null);
    }

    private void OnShowComposerEmojiPicker(object? sender, RoutedEventArgs _)
    {
        GetChatView()?.ShowComposerEmojiPicker(sender);
    }
}
