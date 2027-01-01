using System.ComponentModel;
using Avalonia.Controls;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Shell;
using Serilog;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Hosts the native client diagnostic export dialog and supplies a destination chosen by the user.</summary>
public sealed partial class ClientDiagnosticExportWindow : Window
{
    public ClientDiagnosticExportWindow() => InitializeComponent();

    private ClientDiagnosticExportWindow(Uri? serverAddress) : this()
    {
        var model = new ClientDiagnosticExportViewModel(serverAddress, (token, saveArchive) =>
            this.PickDiagnosticArchiveAsync(Strings.Get("DiagnosticExportChooseFile"), "rokat-diagnostics.zip",
                saveArchive, token));
        DataContext = model;
        model.CloseRequested += Close;
        Closed += (_, _) =>
        {
            model.CloseRequested -= Close;
            model.OnClosed();
        };
    }

    internal static async Task ShowForAsync(Window owner, Uri? serverAddress)
    {
        if (!owner.IsVisible) return;
        ClientDiagnosticExportWindow? dialog = null;
        try
        {
            dialog = new ClientDiagnosticExportWindow(serverAddress);
            await dialog.ShowDialog(owner);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Log.Logger.WriteSafeFailure(error, "ShowClientDiagnosticExport");
            dialog?.Close();
        }
    }
}
