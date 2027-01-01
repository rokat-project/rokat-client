using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Confirms departure from a named server, with cancellation as the keyboard default.</summary>
public sealed partial class ServerLeaveWindow : Window
{
    public string ServerName { get; }
    public string ServerAddress { get; }
    public TextValue ConfirmationTitle { get; }
    public TextValue ConfirmationDescription { get; }
    public TextValue ConfirmationAction { get; }
    public bool IsDestructive { get; }

    public ServerLeaveWindow() : this(string.Empty, string.Empty, ServerLeaveAction.Disconnect)
    {
    }

    public ServerLeaveWindow(string serverName, string serverAddress, ServerLeaveAction action)
    {
        ServerName = serverName;
        ServerAddress = serverAddress;
        var (title, description, label) = action switch
        {
            ServerLeaveAction.Hide => ("ServerLeaveRemoveTitle", "ServerLeaveRemoveDescription", "RemoveServer"),
            ServerLeaveAction.DeleteProfile => ("ServerProfileDeleteTitle", "ServerProfileDeleteDescription",
                "ServerProfileDeleteAction"),
            _ => ("ServerLeaveDisconnectTitle", "ServerLeaveDisconnectDescription", "DisconnectServer")
        };
        ConfirmationTitle = TextValue.Resource(title);
        ConfirmationDescription = TextValue.Resource(description);
        ConfirmationAction = TextValue.Resource(label);
        IsDestructive = action == ServerLeaveAction.DeleteProfile;
        InitializeComponent();
        DataContext = this;
        Opened += (_, _) => CancelButton.Focus();
    }

    public async Task<bool> ShowConfirmationAsync(Window owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resultTask = ShowDialog<bool>(owner);
        await using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        var result = await resultTask;
        token.ThrowIfCancellationRequested();
        return result;
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }
}
