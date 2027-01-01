using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts keyboard-accessible command choices and restores the ordinary composer's focus after selection.</summary>
public sealed partial class BotCommandComposerView : UserControl
{
    public BotCommandComposerView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshShortcutHelp();
        AttachedToVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.Register<BotCommandComposerView, ShortcutBindingsChanged>(this,
                static (view, _) => view.RefreshShortcutHelp());
            Strings.CultureMessenger.Register<BotCommandComposerView, Strings.CultureChangedMessage>(this,
                static (view, _) => view.RefreshShortcutHelp());
        };
        DetachedFromVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            Strings.CultureMessenger.UnregisterAll(this);
        };
    }

    private void RefreshShortcutHelp()
    {
        KeyboardHelp.Text = string.Format(Strings.Culture, Strings.Get("BotCommandKeyboardHelp"),
            ShortcutBindings.GetDisplay(ShortcutAction.SendMessage),
            ShortcutBindings.GetDisplay(ShortcutAction.Dismiss));
    }

    private void OnInlineChoiceClick(object? sender, RoutedEventArgs args)
    {
        RestoreComposerFocus();
    }

    private void OnCommandKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || DataContext is not ViewModels.Chat.TextChatViewModel owner) return;
        // A single-line parameter can submit just like the chat editor. Leave multiline and pickers alone.
        if (args.Source is TextBox { AcceptsReturn: false } input &&
            input.FindAncestorOfType<BotInputFieldView>()?.Field is { IsChoice: false, Type: not "datetime" } &&
            ShortcutBindings.Matches(ShortcutAction.SendMessage, args, ShortcutDefaultModifiers.WithoutShift))
        {
            args.Handled = true;
            if (owner.IsBotCommandOpen && owner.HasSelectedBotCommand && !owner.IsBotCommandBusy &&
                owner.SendCommand.CanExecute(null))
                UiEvent.Observe(owner.InvokeBotCommandCommand.ExecuteAsync(null));
            return;
        }

        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        owner.CloseBotCommandsCommand.Execute(null);
        args.Handled = true;
        RestoreComposerFocus();
    }

    private void RestoreComposerFocus()
    {
        var chat = this.FindAncestorOfType<TextChatView>();
        var owner = DataContext;
        Dispatcher.UIThread.Post(() =>
        {
            if (chat?.DataContext != owner || chat?.ComposerEditor is not { } composer) return;
            composer.Focus();
            composer.SelectionStart = composer.SelectionEnd = composer.CaretIndex = composer.Text?.Length ?? 0;
        });
    }
}
