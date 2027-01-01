using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Creates a tracked link using the current profile session and offers copying inside a compact modal.</summary>
public sealed partial class ConnectionLinkCreateWindow : Window
{
    private readonly ConnectionLinksViewModel? _model;

    public ConnectionLinkCreateWindow()
    {
        InitializeComponent();
    }

    public ConnectionLinkCreateWindow(ConnectionLinksViewModel model) : this()
    {
        _model = model;
        DataContext = model;
        model.ConnectionLinkCreated += OnLinkCreated;
        model.AccessRevoked += OnAccessRevoked;
        Opened += (_, _) => LinkNameInput.Focus();
        Closing += (_, args) => args.Cancel = _model.IsBusy;
        Closed += (_, _) =>
        {
            model.ConnectionLinkCreated -= OnLinkCreated;
            model.AccessRevoked -= OnAccessRevoked;
            model.Dispose();
        };
    }

    private void OnClose(object? sender, RoutedEventArgs args)
    {
        if (_model?.IsBusy != true) Close();
    }

    private void OnLinkCreated(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && _model?.HasCreatedConnectionLink == true) CopyButton.Focus();
        });
    }

    private void OnAccessRevoked(object? sender, EventArgs args)
    {
        if (_model?.IsBusy != true) Close();
    }
}
