using Rokat.Client.Core.Administration;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the active editor, respecting draft confirmation on user close and dropping revoked access immediately.</summary>
internal sealed class AdministrationEditorHost
{
    private IAdministrationEditor? _current;
    public bool ReturnToAdministration { get; set; }
    public event Action<IAdministrationEditor?>? Changed;
    public event Action? ReturnRequested;

    public Task ShowAsync(IAdministrationEditor editor)
    {
        _current = editor;
        editor.CloseRequested += OnClose;
        Changed?.Invoke(editor);
        return editor.InitializeAsync();
    }

    private void OnClose(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, _current)) return;
        CloseEditor(canReturn: true);
    }

    private void CloseEditor(bool canReturn)
    {
        var reopen = canReturn && ReturnToAdministration;
        Reset();
        if (reopen) ReturnRequested?.Invoke();
    }

    public void RequestClose()
    {
        var close = _current?.CloseCommand;
        if (close?.CanExecute(null) == true) close.Execute(null);
    }

    public void Reset()
    {
        ReturnToAdministration = false;
        if (_current is not { } editor) return;
        _current = null;
        editor.CloseRequested -= OnClose;
        editor.Dispose();
        Changed?.Invoke(null);
    }

    public void RefreshAccess(AdministrationClient? client)
    {
        var allowed = _current switch
        {
            AdminUserViewModel { ShowRoles: true } => client?.CanManageRoles == true,
            AdminUserViewModel { ShowDiagnostics: true } => client?.CanOpenSection("diagnostics") == true,
            AdminChannelViewModel channel => channel.ProfileEditor is not null ||
                client?.CanOpenSection(channel.AccessOnly ? "channelAccess" : "channels") == true,
            null or MemberModerationViewModel => true,
            _ => client?.HasFullAccess == true
        };
        if (!allowed) CloseEditor(client?.CanOpenPanel == true);
        else if (_current is AdminChannelViewModel channel) channel.RefreshState();
    }

    public void Dismiss()
    {
        if (_current is AdminUserViewModel { IsBanConfirmationVisible: true } user)
            user.CancelBanCommand.Execute(null);
        else RequestClose();
    }
}
