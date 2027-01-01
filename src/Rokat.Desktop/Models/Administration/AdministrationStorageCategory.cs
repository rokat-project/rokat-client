using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats the localized name and usage of a storage category.</summary>
public sealed record AdministrationStorageCategory(AdminStorageCategoryDto Value)
{
    public string Id => Value.Id;
    public TextValue Name => TextValue.Resource("AdminStorage" + Value.Id);
    public TextValue Size => ViewModels.Administration.AdministrationViewModel.FormatBytes(Value.Bytes);
    public TextValue ClearLabel => TextValue.Resource("AdminStorageClearCategory", Name);

    public TextValue Summary => TextValue.Resource("AdminStorageCategorySummary", Name, Value.Count,
        ViewModels.Administration.AdministrationViewModel.FormatBytes(Value.Bytes));
}
