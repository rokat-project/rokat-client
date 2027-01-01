using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Coordinates copying the overview connection link through the desktop clipboard adapter.</summary>
public sealed partial class AdministrationViewModel
{
    private Func<string, Task<bool>>? _writeClipboardText;
    private int _clipboardContextRevision;

    internal void SetClipboardWriter(Func<string, Task<bool>>? writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) return;
        _writeClipboardText = writer;
        _clipboardContextRevision++;
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
    }

    internal void ClearClipboardWriter(Func<string, Task<bool>> writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) SetClipboardWriter(null);
    }

    private bool CanCopyConnectionLink =>
        !_disposed && _visible && _writeClipboardText is not null && CanManageConnectionLinks &&
        !string.IsNullOrEmpty(ConnectionLink);

    [RelayCommand(CanExecute = nameof(CanCopyConnectionLink), AllowConcurrentExecutions = true)]
    private async Task CopyConnectionLinkAsync()
    {
        if (!CanCopyConnectionLink || _writeClipboardText is not { } writer) return;
        var link = ConnectionLink;
        var revision = _clipboardContextRevision;
        try
        {
            if (await writer(link) && CanReportResult()) ShowClipboardSuccess();
        }
        catch (Exception)
        {
            if (CanReportResult()) ShowClipboardFailure();
        }

        return;

        bool CanReportResult() =>
            !_disposed && _visible && CanManageConnectionLinks && revision == _clipboardContextRevision &&
            ConnectionLink == link;
    }
}
