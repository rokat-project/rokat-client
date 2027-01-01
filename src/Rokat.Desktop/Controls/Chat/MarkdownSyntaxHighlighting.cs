using System.Diagnostics;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Shares lazily loaded TextMate grammars and limits highlighting CPU and token allocations independently of chat history.</summary>
internal static class MarkdownSyntaxHighlighting
{
    private const int MaximumHighlightedCharacters = 64 * 1024;
    private const int MaximumTokenCount = 12_000;
    private static readonly SemaphoreSlim ActiveHighlighting = new(1, 1);
    private static readonly Lazy<Highlighter> Dark = new(() => new Highlighter(ThemeName.DarkPlus));
    private static readonly Lazy<Highlighter> Light = new(() => new Highlighter(ThemeName.LightPlus));

    internal readonly record struct Token(int Start, int Length, string? Color, bool Bold = false, bool Italic = false);

    public static async Task<IReadOnlyList<Token>> HighlightAsync(string code, string language, bool dark,
        CancellationToken cancellationToken)
    {
        await ActiveHighlighting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => (dark ? Dark : Light).Value.Highlight(code, language, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ActiveHighlighting.Release();
        }
    }

    /// <summary>Owns one bounded theme registry shared by visible code blocks rather than one registry per message.</summary>
    private sealed class Highlighter
    {
        private readonly RegistryOptions _options;
        private readonly Registry _registry;

        public Highlighter(ThemeName theme)
        {
            _options = new RegistryOptions(theme);
            _registry = new Registry(_options);
        }

        public List<Token> Highlight(string code, string language, CancellationToken cancellationToken)
        {
            var scope = _options.GetScopeByLanguageId(language.ToLowerInvariant()) ??
                        _options.GetScopeByExtension("." + language);
            if (scope is null)
            {
                var alias = _options.GetAvailableLanguages().FirstOrDefault(x => x.Aliases?.Any(a =>
                    string.Equals(a, language, StringComparison.OrdinalIgnoreCase)) == true);
                if (alias is not null) scope = _options.GetScopeByLanguageId(alias.Id);
            }

            if (scope is null || _registry.LoadGrammar(scope) is not { } grammar) return [];
            var theme = _registry.GetTheme();
            var tokens = new List<Token>();
            IStateStack? stack = null;
            var watch = Stopwatch.StartNew();
            var offset = 0;
            while (offset < code.Length && offset < MaximumHighlightedCharacters && tokens.Count < MaximumTokenCount &&
                   watch.ElapsedMilliseconds < 150)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lineEnd = code.IndexOf('\n', offset);
                if (lineEnd < 0) lineEnd = code.Length;
                var line = code[offset..lineEnd];
                if (line.Length > 16 * 1024 || lineEnd > MaximumHighlightedCharacters) break;
                var result = grammar.TokenizeLine(line, stack, TimeSpan.FromMilliseconds(20));
                stack = result.RuleStack;
                var position = 0;
                foreach (var token in result.Tokens)
                {
                    var start = Math.Clamp(token.StartIndex, position, line.Length);
                    var end = Math.Clamp(token.EndIndex, start, line.Length);
                    if (start > position) Append(tokens, new Token(offset + position, start - position, null));
                    if (end > start)
                    {
                        var foreground = 0;
                        var style = TextMateSharp.Themes.FontStyle.NotSet;
                        foreach (var rule in theme.Match(token.Scopes))
                        {
                            if (foreground == 0 && rule.foreground != 0) foreground = rule.foreground;
                            if (style == TextMateSharp.Themes.FontStyle.NotSet &&
                                rule.fontStyle != TextMateSharp.Themes.FontStyle.NotSet)
                                style = rule.fontStyle;
                        }

                        Append(tokens, new Token(offset + start, end - start,
                            foreground == 0 ? null : theme.GetColor(foreground),
                            style != TextMateSharp.Themes.FontStyle.NotSet &&
                            (style & TextMateSharp.Themes.FontStyle.Bold) != 0,
                            style != TextMateSharp.Themes.FontStyle.NotSet &&
                            (style & TextMateSharp.Themes.FontStyle.Italic) != 0));
                    }

                    position = end;
                    if (tokens.Count >= MaximumTokenCount) break;
                }

                if (position < line.Length) Append(tokens, new Token(offset + position, line.Length - position, null));
                if (lineEnd < code.Length) Append(tokens, new Token(lineEnd, 1, null));
                offset = lineEnd < code.Length ? lineEnd + 1 : code.Length;
            }

            if (offset < code.Length) Append(tokens, new Token(offset, code.Length - offset, null));
            return tokens;
        }

        private static void Append(List<Token> tokens, Token token)
        {
            if (tokens.Count > 0 && tokens[^1] is var previous && previous.Start + previous.Length == token.Start &&
                previous.Color == token.Color && previous.Bold == token.Bold && previous.Italic == token.Italic)
                tokens[^1] = previous with { Length = previous.Length + token.Length };
            else tokens.Add(token);
        }
    }
}
