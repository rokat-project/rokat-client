using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Runs database maintenance independently of the data storage settings draft.</summary>
public sealed partial class AdministrationViewModel
{
    private bool CanCompactSqlite => CanEdit && SupportsSqliteCompaction &&
                                     SelectedSection?.Id == "dataRetention" && SettingsLoaded("dataRetention");

    [RelayCommand(CanExecute = nameof(CanCompactSqlite))]
    private Task CompactSqliteAsync()
    {
        return RunAsync(async () =>
        {
            await Client.ExecuteAsync((api, address, token, ct) =>
                api.CompactSqliteAsync(address, token, new CompactSqliteRequest(Guid.NewGuid()), ct), _lifetime.Token);
            Status = TextValue.Resource("AdminSqliteCompacted");
        });
    }
}
