using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Validates the server name draft and explains invalid input.</summary>
public sealed partial class AdministrationViewModel
{
    public bool IsGeneralNameInvalid => CanManageServerSettings && SettingsLoaded("general") &&
                                        NameDraft.Trim().Length is 0 or > ServerAppearanceLimits.NameLength;

    public TextValue GeneralNameHint => !IsGeneralNameInvalid ? string.Empty :
        string.IsNullOrWhiteSpace(NameDraft) ? TextValue.Resource("UiServerNameRequired") :
        TextValue.Resource("AdminGeneralNameInvalid", ServerAppearanceLimits.NameLength);
}
