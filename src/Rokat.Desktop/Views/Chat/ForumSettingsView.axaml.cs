using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Input;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts editable forum rules and settings for the selected forum.</summary>
public sealed partial class ForumSettingsView : UserControl
{
    public ForumSettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is ViewModels.Chat.TextChatViewModel { IsForumSettingsOpen: true })
                this.FindControl<TextBox>("ForumGuidelinesInput")?.Focus();
        });
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnSettingsCancel(object? sender, RoutedEventArgs args) =>
        this.FindAncestorOfType<ForumView>()?.RestoreSettingsFocus();

    private void OnRequestChannelDelete(object? sender, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is ViewModels.Chat.TextChatViewModel { IsForumChannelDeleteConfirmationOpen: true })
                this.FindControl<Button>("ForumDeleteCancelButton")?.Focus(NavigationMethod.Tab);
        });
    }

    private void OnCancelChannelDelete(object? sender, RoutedEventArgs args) => RestoreDeleteRequestFocus();

    internal void RestoreDeleteRequestFocus()
    {
        Dispatcher.UIThread.Post(() => ForumDeleteRequestButton.Focus(NavigationMethod.Tab));
    }

    private void OnChooseDefaultReaction(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not ViewModels.Chat.TextChatViewModel owner || sender is not Control anchor ||
            owner.CreateForumDefaultReactionPicker() is not { } picker) return;
        var flyout = EmojiPickerView.CreateFlyout(picker, TopLevel.GetTopLevel(this));
        picker.EmojiSelected += _ => flyout.Hide();
        flyout.Closed += (_, _) => picker.Dispose();
        flyout.ShowAt(anchor);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.ToggleMarkdownPreview, args)) return;
        var editor = args.Source as TextBox;
        var formatting = this.FindControl<MarkdownFormattingBar>("ForumGuidelinesFormatting");
        if (editor?.IsKeyboardFocusWithin != true || !editor.IsEffectivelyEnabled || editor.IsReadOnly ||
            formatting?.IsFormattingAllowed != true) return;
        formatting.TogglePreview();
        args.Handled = true;
    }
}
