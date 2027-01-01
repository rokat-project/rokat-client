using Rokat.Desktop.Infrastructure.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Diagnostics;
using Rokat.Desktop.Localization;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Tracks consent and writes a client diagnostic archive selected through a native destination picker.</summary>
internal sealed partial class ClientDiagnosticExportViewModel(Uri? serverAddress,
    Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task<bool>>, Task<bool?>> pickDestination) : ObservableObject
{
    private CancellationTokenSource? _operation;
    private bool _closed;

    public bool CanIncludeServerAddress => serverAddress is not null;
    public event Action? CloseRequested;

    [ObservableProperty] public partial bool IncludeServerAddress { get; set; }
    [ObservableProperty] public partial bool IsExporting { get; private set; }
    [ObservableProperty]
    public partial TextValue? Status { get; private set; }

    [ObservableProperty] public partial bool StatusIsError { get; private set; }

    [RelayCommand]
    private void DismissStatus() => Status = null;

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (_closed || _operation is not null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        var includeServerAddress = CanIncludeServerAddress && IncludeServerAddress;
        IsExporting = true;
        StatusIsError = false;
        Status = TextValue.Resource("DiagnosticExportTitle");
        bool? result;
        try
        {
            result = await pickDestination(operation.Token, (destination, token) => LocalDiagnosticArchiveSave.SaveAsync(destination.Path,
                (stream, writeToken) => ClientDiagnosticExport.Shared.ExportAsync(stream, includeServerAddress,
                    serverAddress, writeToken), token, destination.OverwriteConfirmed));
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (operation.IsCancellationRequested) return;

            Log.Logger.WriteSafeFailure(error, "SaveClientDiagnosticArchive");
            StatusIsError = true;
            Status = TextValue.Resource("DiagnosticExportFailed");
            return;
        }
        finally
        {
            _operation = null;
            if (!operation.IsCancellationRequested) IsExporting = false;
        }

        if (operation.IsCancellationRequested) return;
        if (result.HasValue) CloseRequested?.Invoke();
        else Status = null;
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();

    internal void OnClosed()
    {
        _closed = true;
        _operation?.Cancel();
    }
}
