using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Displays the localized name of a topic thumbnail in the picker.</summary>
public sealed record ForumThumbnailChoice(Guid? Id, TextValue Name, bool Preserve = false)
{
    public override string ToString()
    {
        return LocalizationService.Current.Render(Name);
    }
}
