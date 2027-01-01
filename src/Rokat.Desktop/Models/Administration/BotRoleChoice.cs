using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Keeps an assignable role selected by stable identity while displaying its local name and colour.</summary>
public sealed partial class BotRoleChoice(Guid id, string name, bool selected, string? color = null) : ObservableObject
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public string? Color { get; } = color;
    [ObservableProperty] public partial bool Selected { get; set; } = selected;
}
