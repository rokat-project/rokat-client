using System.Windows.Input;
using Avalonia.Input;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.Views.Chat;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Routes foreground shortcuts and gives the default answer chord priority over message sending.</summary>
public sealed partial class MainWindow
{
    private readonly HashSet<Key> _handledCallShortcutKeys = [];

    private void OnCallShortcutKeyDown(object? sender, KeyEventArgs args)
    {
        if (_handledCallShortcutKeys.Contains(args.Key))
        {
            if (ShortcutBindings.IsRepeat(args))
            {
                args.Handled = true;
                return;
            }

            _handledCallShortcutKeys.Remove(args.Key);
        }

        if (args is { Key: Key.Enter, KeyModifiers: KeyModifiers.Control } && TopBarSurface.IsEffectivelyEnabled &&
            _viewModel is { IsChatCovered: false, IsSettingsOpen: false, DirectMessages: { IsIncomingCall: true } calls } &&
            ShortcutBindings.MatchesOnce(ShortcutAction.AcceptIncomingCall, args))
            ExecuteCallShortcut(calls.AcceptCallCommand, args);
    }

    private void ExecuteCallShortcut(ICommand command, KeyEventArgs args)
    {
        _handledCallShortcutKeys.Add(args.Key);
        args.Handled = true;
        if (command.CanExecute(null)) command.Execute(null);
    }

    private void HandleWorkspaceShortcut(MainWindowViewModel model, KeyEventArgs args)
    {
        switch (model)
        {
            case { IsChatCovered: false, IsDiscoveryOpen: true }:
                if (ShortcutBindings.MatchesOnce(ShortcutAction.SearchConversation, args))
                    args.Handled = DiscoveryView?.FocusSearch() == true;
                break;
            case { IsChatCovered: false, IsCatalogOpen: true } when CatalogPanel.Content is Files.FileCatalogView catalog:
                if (ShortcutBindings.MatchesOnce(ShortcutAction.SearchConversation, args))
                    args.Handled = catalog.FocusSearch();
                break;
            case { IsChatCovered: false, ShowDirectMessagesWorkspace: true }
                when DirectMessagesWorkspaceHost.Content is DirectMessagesView directMessages:
                directMessages.TryHandleSearchShortcut(args);
                break;
            case { IsChatCovered: false, ShowChannelConversation: true, Chat: { } chat }
                when ShortcutBindings.MatchesOnce(ShortcutAction.SearchConversation, args):
                if (!chat.IsSearchOpen)
                    chat.ToggleSearchCommand.Execute(null);
                else
                    this.GetVisualDescendants().OfType<MessageSearchView>()
                        .FirstOrDefault(view => view.IsEffectivelyVisible && ReferenceEquals(view.DataContext, chat.SearchPanel))
                        ?.FocusInput();
                args.Handled = true;
                break;
        }

        if (args.Handled || model.Voice is not { IsAfk: false } voice) return;
        if (ShortcutBindings.MatchesOnce(ShortcutAction.ToggleMicrophone, args))
        {
            voice.EffectiveMuted = !voice.EffectiveMuted;
            args.Handled = true;
        }
        else if (!args.Handled && ShortcutBindings.MatchesOnce(ShortcutAction.ToggleSpeakers, args))
        {
            voice.Deafened = !voice.Deafened;
            args.Handled = true;
        }
    }

    private void HandleIncomingCallShortcut(MainWindowViewModel model, KeyEventArgs args)
    {
        if (model.IsChatCovered || !TopBarSurface.IsEffectivelyEnabled ||
            model.DirectMessages is not { IsIncomingCall: true } calls) return;
        if (ShortcutBindings.MatchesOnce(ShortcutAction.AcceptIncomingCall, args))
            ExecuteCallShortcut(calls.AcceptCallCommand, args);
        else if (!args.Handled && ShortcutBindings.MatchesOnce(ShortcutAction.DeclineIncomingCall, args))
            ExecuteCallShortcut(calls.DeclineCallCommand, args);
    }
}
