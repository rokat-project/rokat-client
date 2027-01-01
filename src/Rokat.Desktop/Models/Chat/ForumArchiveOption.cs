using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Displays the localized archive interval in the picker.</summary>
public sealed record ForumArchiveOption(int Minutes, TextValue Label)
{
    public override string ToString()
    {
        return LocalizationService.Current.Render(Label);
    }
}
