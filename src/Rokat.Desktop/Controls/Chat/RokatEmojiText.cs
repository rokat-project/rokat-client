using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Writes native text, Unicode emoji and server emoji images without parsing ordinary chat text as Markdown.</summary>
internal static class RokatEmojiText
{
    internal const int ServerEmojiLength = 41;

    internal static TextBlock? CreateTooltip(Control owner, string? name)
    {
        if (name is null) return null;
        // Standalone emoji have a large line height. Keep the name at normal chat text size.
        var tip = new TextBlock { Text = $":{name}:", LineHeight = double.NaN };
        tip.Bind(TextBlock.FontSizeProperty, owner.GetResourceObservable("RokatChatFontSize"));
        return tip;
    }

    public static bool MayContainEmoji(ReadOnlySpan<char> text)
    {
        if (text.Contains(":server:", StringComparison.Ordinal)) return true;
        foreach (var character in text)
            if (character is >= '\u2000' and <= '\u33FF' or >= '\uD800' and <= '\uDFFF' or '\uFE0F' or '\u00A9'
                or '\u00AE')
                return true;
        return false;
    }

    public static bool IsSingleEmoji(string text)
    {
        var span = text.AsSpan();
        return IsServerEmoji(span) || (MayContainEmoji(span) && EmojiCatalog.IsEmoji(span));
    }

    internal static bool IsServerEmoji(ReadOnlySpan<char> text)
    {
        return text.Length == ServerEmojiLength &&
               text.StartsWith(":server:",
                   StringComparison.Ordinal) && text[^1] == ':' &&
               Guid.TryParseExact(text.Slice(8, 32), "N", out _);
    }

    public static void Write(SafeMarkdownView owner, string value, Action<Inline> write)
    {
        if (value.Length == 0) return;
        if (!MayContainEmoji(value.AsSpan()))
        {
            write(new Run(value));
            return;
        }

        var ordinaryStart = 0;
        for (var index = 0; index < value.Length;)
        {
            if (value.Length - index >= ServerEmojiLength &&
                IsServerEmoji(value.AsSpan(index, ServerEmojiLength)))
            {
                if (ordinaryStart < index) write(new Run(value[ordinaryStart..index]));
                var emoji = new ChatEmojiView
                {
                    Emoji = value.Substring(index, ServerEmojiLength),
                    Catalog = owner.ServerEmojis
                };
                var size = owner.UsesLargeEmoji ? "RokatChatSingleEmojiFontSize" : "RokatChatEmojiFontSize";
                emoji.Bind(ChatEmojiView.ImageSizeProperty, owner.GetResourceObservable(size));
                emoji.Bind(TemplatedControl.FontSizeProperty, owner.GetResourceObservable(size));
                write(new InlineUIContainer(emoji) { BaselineAlignment = BaselineAlignment.Center });
                index += ServerEmojiLength;
                ordinaryStart = index;
                continue;
            }

            var elementLength = StringInfo.GetNextTextElementLength(value.AsSpan(index));
            var element = value.AsSpan(index, elementLength);
            if (MayContainEmoji(element) && EmojiCatalog.IsEmoji(element))
            {
                if (ordinaryStart < index) write(new Run(value[ordinaryStart..index]));
                var run = new MarkdownEmojiRun(element.ToString()) { FontFamily = App.EmojiFontFamily };
                run.Bind(TextElement.FontSizeProperty, owner.GetResourceObservable(
                    owner.UsesLargeEmoji ? "RokatChatSingleEmojiFontSize" : "RokatChatEmojiFontSize"));
                write(run);
                ordinaryStart = index + elementLength;
            }

            index += elementLength;
        }

        if (ordinaryStart < value.Length) write(new Run(value[ordinaryStart..]));
    }
}
