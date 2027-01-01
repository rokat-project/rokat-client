using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Attaches a platform clipboard writer to the tracked connection links panel.</summary>
public sealed partial class ConnectionLinksView : UserControl
{
    private readonly Func<string, Task<bool>> _writeClipboardText;
    private ConnectionLinksViewModel? _model;

    public ConnectionLinksView()
    {
        _writeClipboardText = this.TryWriteClipboardTextAsync;
        InitializeComponent();
        this.ObserveAttachedDataContext<ConnectionLinksViewModel>(ObserveModel);
    }

    private void ObserveModel(ConnectionLinksViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        _model?.ClearClipboardWriter(_writeClipboardText);
        _model = model;
        _model?.SetClipboardWriter(_writeClipboardText);
    }
}
