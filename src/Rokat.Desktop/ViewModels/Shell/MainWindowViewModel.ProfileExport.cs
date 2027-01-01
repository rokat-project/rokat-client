using Rokat.Desktop.Infrastructure.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Connects profile export to the shell's file picker and lifetime.</summary>
public sealed partial class MainWindowViewModel
{
    private Func<CancellationToken, Task<PickedLocalFile?>>? _profileArchivePicker;
    private readonly PasswordCredentialStore? _profileCredentialStore;

    [ObservableProperty] public partial Profile.ProfileExportViewModel? ProfileExport { get; private set; }

    public void SetProfileArchivePicker(Func<CancellationToken, Task<PickedLocalFile?>>? picker)
    {
        _profileArchivePicker = picker;
        ProfileExport?.SetPicker(picker);
    }

    private void EnsureProfileExport()
    {
        if (ProfileExport is not null) return;
        var export = new Profile.ProfileExportViewModel(_logger, _profileCredentialStore, _lifetime.Token);
        export.SetPicker(_profileArchivePicker);
        ProfileExport = export;
    }
}
