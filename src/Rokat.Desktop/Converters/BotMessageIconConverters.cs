using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses the glyphs for bot operation states shown in chat.</summary>
public static class BotMessageIconConverters
{
    public static FuncValueConverter<TextValue, LucideIconKind> Status { get; } = new(status => status?.ResourceKey switch
    {
        "BotExecuting" or "BotInteractionPending" or "BotInteractionDeferred" or "BotInteractionCancellationRequested"
            => LucideIconKind.LoaderCircle,
        "BotPrivateResponse" => LucideIconKind.Lock,
        "BotInteractionWaitingForInput" => LucideIconKind.MessageSquare,
        "BotInteractionCompleted" => LucideIconKind.Check,
        _ => LucideIconKind.CircleExclamationPoint
    });
}
