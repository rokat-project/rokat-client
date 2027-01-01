using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts topic lifecycle actions above the shared message timeline.</summary>
public sealed partial class ForumTopicHeaderView : UserControl
{
    public ForumTopicHeaderView()
    {
        InitializeComponent();
        ForumPostCustomTagInput.AddHandler(KeyDownEvent, OnCustomTagKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnCancelKeyDown, RoutingStrategies.Bubble);
        ForumPostTagErrorText.PropertyChanged += (_, args) =>
        {
            if (args.Property != IsVisibleProperty || !ForumPostTagErrorText.IsVisible) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ForumPostTagErrorText.IsEffectivelyVisible) ForumPostTagErrorText.BringIntoView();
            }, DispatcherPriority.Loaded);
        };
    }

    private void OnEditTopic(object? sender, RoutedEventArgs args)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is ViewModels.Chat.TextChatViewModel { IsForumPostEditorOpen: true })
                this.FindControl<TextBox>("ForumPostTitleInput")?.Focus();
        });
    }

    private void OnCancelEditor(object? sender, RoutedEventArgs args)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            this.FindControl<Button>("ForumTopicActionsButton")?.Focus(NavigationMethod.Tab));
    }

    private void OnRequestDelete(object? sender, RoutedEventArgs args)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is ViewModels.Chat.TextChatViewModel { IsForumDeleteConfirmationOpen: true })
                this.FindControl<Button>("ForumPostDeleteCancelButton")?.Focus(NavigationMethod.Tab);
        });
    }

    private void OnCancelKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                ShortcutDefaultModifiers.Any) ||
            DataContext is not ViewModels.Chat.TextChatViewModel owner) return;
        if (owner.IsForumDeleteConfirmationOpen) owner.CancelForumPostDeleteCommand.Execute(null);
        else if (owner.IsForumPostEditorOpen) owner.CancelForumPostEditorCommand.Execute(null);
        else return;
        args.Handled = true;
        OnCancelEditor(sender, args);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args) =>
        UiEvent.Observe(HandleEditorKeyAsync(args));

    private async Task HandleEditorKeyAsync(KeyEventArgs args)
    {
        if (args.Handled || DataContext is not ViewModels.Chat.TextChatViewModel { IsForumPostEditorOpen: true } owner) return;
        if (!ShortcutBindings.Matches(ShortcutAction.SaveOrSubmit, args)) return;

        args.Handled = true;
        if (owner.CanSaveForumPost) await owner.SaveForumPostCommand.ExecuteAsync(null);
    }

    private void OnCustomTagKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.AddForumTag, args) ||
            DataContext is not ViewModels.Chat.TextChatViewModel owner ||
            !owner.AddForumPostTagCommand.CanExecute(null)) return;
        owner.AddForumPostTagCommand.Execute(null);
        args.Handled = true;
    }
}
