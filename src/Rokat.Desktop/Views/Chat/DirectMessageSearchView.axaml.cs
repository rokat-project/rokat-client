using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Displays local search results and reports the selected message to the conversation view.</summary>
public sealed partial class DirectMessageSearchView : UserControl
{
    public DirectMessageSearchView()
    {
        InitializeComponent();
    }

    public event EventHandler<DirectMessageSearchSelectedEventArgs>? MessageSelected;

    internal void FocusInput() => SearchInput.Focus();

    private void OnResultClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: DirectMessageRow result })
            MessageSelected?.Invoke(this, new DirectMessageSearchSelectedEventArgs(result.Id));
    }
}

/// <summary>Identifies the message selected in the local search results.</summary>
public sealed class DirectMessageSearchSelectedEventArgs(Guid messageId) : EventArgs
{
    public Guid MessageId { get; } = messageId;
}
