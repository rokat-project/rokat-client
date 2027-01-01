using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats safe file metadata without exposing physical storage paths.</summary>
public sealed record AdministrationStorageFile(AdminStorageFileDto Value)
{
    public string Name => Value.Name;
    public TextValue Size => ViewModels.Administration.AdministrationViewModel.FormatBytes(Value.Size);

    public TextValue Owner => string.IsNullOrEmpty(Value.OwnerName)
        ? TextValue.Resource("AdminStorageServerOwner")
        : TextValue.Resource("AdminStorageOwner", Value.OwnerName);

    public TextValue Context => Value.Category == "profiles" ? TextValue.Resource("AdminStorage" + Value.ContextName) :
        string.IsNullOrEmpty(Value.ContextName) ? TextValue.Resource("AdminStorage" + Value.Category) :
        TextValue.Resource("UiChannelLabel", Value.ContextName);

    public TextValue CreatedAt =>
        Value.CreatedAt is { } date ? TextValue.Raw("{0:g}", date.ToLocalTime()) : string.Empty;
}
