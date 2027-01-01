using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Profile;

public sealed record ManualGameProcess(string ExecutableName, string DisplayName, bool HasWindow = false);

/// <summary>One process or a non-selectable group heading in the game picker.</summary>
public sealed record GameProcessChoice(ManualGameProcess? Process, TextValue? Heading = null)
{
    public bool IsProcess => Process is not null;
}
