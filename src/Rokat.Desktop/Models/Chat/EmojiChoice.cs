using Rokat.Client.Core.Text;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Describes a picker entry and its chat shortcode, independently of its accessible name.</summary>
public sealed record EmojiChoice(string Symbol, string Name, ServerEmojiDto? ServerEmoji = null)
{
    public object Content => (object?)ServerEmoji ?? Symbol;
    public string? Shortcode => (ServerEmoji?.Name ?? EmojiShortcodes.GetName(Symbol)) is { } code ? $":{code}:" : null;
}
