using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Input;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Displays server message search and handles keyboard dismissal.</summary>
public sealed partial class MessageSearchView : UserControl
{
    public MessageSearchView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    internal void FocusInput() => this.FindControl<TextBox>("SearchInput")?.Focus();

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                ShortcutDefaultModifiers.Any) ||
            DataContext is not ViewModels.Chat.MessageSearchViewModel model) return;
        model.CloseCommand.Execute(null);
        args.Handled = true;
    }
}
