using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Retains a category selection while translating the built-in root option.</summary>
public sealed class ChannelParentOption(Guid? id, string name, bool isUnavailable = false) : ObservableObject
{
    public Guid? Id { get; } = id;

    public TextValue Name => Id is null ? TextValue.Resource("RootCategory") :
        isUnavailable ? TextValue.Resource("UnavailableCategory") : name;
}
