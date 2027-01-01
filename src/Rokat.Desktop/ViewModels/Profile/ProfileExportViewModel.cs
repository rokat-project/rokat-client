using Rokat.Desktop.Infrastructure.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Profiles;
using Serilog;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Owns profile archive selection, export cancellation and status.</summary>
public sealed partial class ProfileExportViewModel(
    ILogger logger,
    PasswordCredentialStore? store,
    CancellationToken lifetime) : ObservableObject
{
    private Func<CancellationToken, Task<PickedLocalFile?>>? _picker;

    [ObservableProperty] public partial TextValue StatusText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool StatusIsError { get; private set; }
    [ObservableProperty] public partial bool IsExporting { get; private set; }

    [RelayCommand]
    private void DismissStatus() => StatusText = string.Empty;

    internal void SetPicker(Func<CancellationToken, Task<PickedLocalFile?>>? picker)
    {
        _picker = picker;
        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool CanExport()
    {
        return store is not null && _picker is not null && !lifetime.IsCancellationRequested;
    }

    [RelayCommand(CanExecute = nameof(CanExport), IncludeCancelCommand = true)]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        if (store is null || _picker is not { } picker || lifetime.IsCancellationRequested) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        request.CancelAfter(TimeSpan.FromMinutes(10));
        var token = request.Token;
        IsExporting = true;
        StatusIsError = false;
        StatusText = string.Empty;
        try
        {
            var destination = await picker(token);
            token.ThrowIfCancellationRequested();
            if (destination is null) return;
            StatusText = TextValue.Resource("ExportProfile");
            await DesktopProfileExporter.ExportAsync(destination.Path, store, token, destination.OverwriteConfirmed);
            if (!lifetime.IsCancellationRequested) StatusText = TextValue.Resource("ProfileExported");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!lifetime.IsCancellationRequested) StatusText = TextValue.Resource("ProfileExportCancelled");
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "ExportProfile");
            if (!lifetime.IsCancellationRequested)
            {
                StatusIsError = true;
                StatusText = TextValue.Resource("ProfileExportFailed");
            }
        }
        finally
        {
            IsExporting = false;
        }
    }
}
