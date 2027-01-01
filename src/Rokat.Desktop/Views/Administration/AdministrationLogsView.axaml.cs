using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Displays bounded live server logs in the diagnostics section.</summary>
public sealed partial class AdministrationLogsView : UserControl
{
    private AdministrationLogsViewModel? _model;
    private CancellationTokenSource? _attachment;
    private Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task<bool>>, Task<bool?>>? _archivePicker;
    private bool _pickerOpen;

    public AdministrationLogsView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AdministrationLogsViewModel>(ObserveModel);
    }

    private void ObserveModel(AdministrationLogsViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        DetachModel();
        _model = model;
        if (model is null) return;
        _attachment = new CancellationTokenSource();
        _archivePicker = (token, save) => PickArchiveDestinationAsync(save, token);
        model.SetArchiveDestinationPicker(_archivePicker);
    }

    private void DetachModel()
    {
        _attachment?.Cancel();
        _attachment?.Dispose();
        _attachment = null;
        if (_model is { } model && _archivePicker is { } picker) model.ClearArchiveDestinationPicker(picker);
        _archivePicker = null;
        _model = null;
    }

    private async Task<bool?> PickArchiveDestinationAsync(Func<PickedLocalFile, CancellationToken, Task<bool>> saveArchive, CancellationToken cancellationToken)
    {
        if (_pickerOpen || _attachment is not { } attachment ||
            !ReferenceEquals(_model, DataContext) || TopLevel.GetTopLevel(this) is not { } owner) return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attachment.Token);
        _pickerOpen = true;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await owner.PickDiagnosticArchiveAsync(
                LocalizationService.Current.Render(TextValue.Resource("AdminDiagnosticsArchiveExport")),
                "rokat-server-diagnostics.zip", saveArchive, linked.Token);
        }
        finally
        {
            _pickerOpen = false;
        }
    }
}
