using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses the glyphs for news sources and the actions available on a news card.</summary>
public static class NewsFeedIconConverters
{
    public static FuncValueConverter<NewsFeedCard, LucideIconKind> Action { get; } =
        new(card => card?.Link is not null ? LucideIconKind.ExternalLink : LucideIconKind.ChevronRight);

    public static FuncValueConverter<NewsFeedCard, LucideIconKind> Item { get; } = new(card =>
        card?.IsOfficial == false ? LucideIconKind.Megaphone : LucideIconKind.Newspaper);
}
