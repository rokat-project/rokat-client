using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Rokat.Contracts.Channels;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Parses mention queries, finds completions and applies the selected mention to the draft.</summary>
public sealed partial class TextChatViewModel
{
    private (Guid Channel, string Content)? _pendingMassMention;
    private (Guid Channel, string Content)? _approvedMassMention;
    private IReadOnlyList<string> _recognizedMentions = [];
    private MentionIndex? _mentionIndex;
    private static readonly MentionIndex AllMentionIndex = new(["all"], ["all"], false);
    private MentionSuggestionItem[]? _mentionSuggestions;

    private void InvalidateMentionIndex()
    {
        _mentionIndex = null;
        _mentionSuggestions = null;
    }

    private MentionIndex GetMentionIndex() => _mentionIndex ??= new MentionIndex(
        MemberDirectory.Groups.SelectMany(group => group.Members)
            .SelectMany(member => member.Roles.Select(role => role.Name).Prepend(member.DisplayName)),
        MemberDirectory.Groups.SelectMany(group => group.Members).SelectMany(member => member.Source.Roles)
            .Where(role => role.Id == BuiltInRoleIds.Everyone).Select(role => role.Name));

    public bool IsMassMentionConfirmationVisible => _pendingMassMention.HasValue;
    public IReadOnlyList<string> RecognizedMentions => _recognizedMentions;
    public bool ShowRecognizedMentions => _recognizedMentions.Count > 0 && !IsMassMentionConfirmationVisible;

    private void RefreshRecognizedMentions()
    {
        var content = Draft;
        var mentions = content.Contains('@')
            ? GetMentionIndex().Find(content).Select(match => match.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        var badges = mentions.Take(3).ToList();
        if (mentions.Length > 3) badges.Add($"+{mentions.Length - 3}");
        if (_recognizedMentions.SequenceEqual(badges)) return;
        _recognizedMentions = badges;
        OnPropertyChanged(nameof(RecognizedMentions));
        OnPropertyChanged(nameof(ShowRecognizedMentions));
    }

    internal static IReadOnlyList<string> FindRecognizedMentions(string content, IEnumerable<string> names)
        => new MentionIndex(names, []).Find(content).Select(match => match.Text)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private bool RequireMassMentionConfirmation(Guid channel, string content)
    {
        var snapshot = (channel, content);
        if (_approvedMassMention == snapshot)
        {
            _approvedMassMention = null;
            return false;
        }

        if (!ContainsMassMention(content)) return false;
        _pendingMassMention = snapshot;
        OnPropertyChanged(nameof(IsMassMentionConfirmationVisible));
        OnPropertyChanged(nameof(ShowRecognizedMentions));
        return true;
    }

    internal bool ContainsMassMention(string content)
        => content.Contains('@') && (AllMentionIndex.Find(content).Count > 0 ||
            GetMentionIndex().Find(content).Any(match => match.IsMass));

    internal static bool ContainsWholeMention(string content, string name)
        => !string.IsNullOrWhiteSpace(name) && new MentionIndex([name], [name]).Find(content)
            .Any(match => match.Text.Equals("@" + name, StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private void CancelMassMention()
    {
        _pendingMassMention = null;
        _approvedMassMention = null;
        OnPropertyChanged(nameof(IsMassMentionConfirmationVisible));
        OnPropertyChanged(nameof(ShowRecognizedMentions));
    }

    [RelayCommand]
    private async Task ConfirmMassMentionAsync()
    {
        var pending = _pendingMassMention;
        CancelMassMention();
        if (pending is not { } snapshot || SelectedSummary?.Id != snapshot.Channel || Draft != snapshot.Content)
            return;
        _approvedMassMention = snapshot;
        try { await SendAsync(); }
        finally { _approvedMassMention = null; }
    }

    internal static bool TryGetMentionQuery(string text, int caret, out int start, out string query)
    {
        start = -1;
        query = string.Empty;
        if (caret <= 0 || caret > text.Length || !CanEndMentionBefore(text, caret)) return false;

        start = text.LastIndexOf('@', caret - 1);
        if (start < 0 || (start > 0 && !CanStartMentionAfter(text[start - 1])) ||
            IsInsideAddress(text, start) ||
            text.AsSpan(start + 1, caret - start - 1).IndexOfAny('\r', '\n') >= 0)
        {
            start = -1;
            return false;
        }

        query = text[(start + 1)..caret];
        return true;
    }

    internal bool IsCurrentMentionCompletion(string? sourceText, Guid? sourceChannel, string text) =>
        CanCompose && SelectedSummary?.Id == sourceChannel && text == sourceText;

    internal bool TryInsertMention(string text, int start, int end, int maximumLength, MentionSuggestionItem item,
        out int caret)
    {
        caret = 0;
        if (!CanCompose || start < 0 || end > text.Length || start >= end) return false;
        var insertion = item.Mention + " ";
        if (text.Length - (end - start) + insertion.Length > maximumLength) return false;

        Draft = text[..start] + insertion + text[end..];
        caret = start + insertion.Length;
        return true;
    }

    private static bool CanStartMentionAfter(char value)
    {
        return !char.IsLetterOrDigit(value) && value is not ('_' or '-' or '.' or '@' or '/' or '\\') &&
               char.GetUnicodeCategory(value) is not (UnicodeCategory.NonSpacingMark or
                   UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);
    }

    private static bool IsMentionNameContinuation(char value)
    {
        return char.IsLetterOrDigit(value) || value is '_' or '-' or '@' ||
               char.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or
                   UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    private static bool CanEndMentionBefore(string text, int caret)
    {
        return caret == text.Length || (!IsMentionNameContinuation(text[caret]) &&
                                        !(text[caret] == '.' && caret + 1 < text.Length &&
                                          IsMentionNameContinuation(text[caret + 1])));
    }

    public IReadOnlyList<MentionSuggestionItem> FindMentionSuggestions(string query)
    {
        if (_mentionSuggestions is null)
        {
            var members = MemberDirectory.Groups.SelectMany(group => group.Members).DistinctBy(member => member.UserId)
                .ToArray();
            var users = members.Select(member => (Name: member.DisplayName, IsRole: false));
            var roles = members.SelectMany(member => member.Roles).DistinctBy(role => role.Id)
                .Select(role => (role.Name, IsRole: true));

            _mentionSuggestions = users.Concat(roles)
                .Where(item => !item.Name.Equals("all", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.IsRole)
                .Select(item => new MentionSuggestionItem(item.Name, item.IsRole))
                .ToArray();
        }
        return query.Length > 0 && "all".StartsWith(query, StringComparison.OrdinalIgnoreCase)
            ? [new MentionSuggestionItem("all", true),
                .. _mentionSuggestions.Where(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)).Take(29)]
            : [.. _mentionSuggestions.Where(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)).Take(30)];
    }

    /// <summary>Matches complete member and role names, preferring the longest match at each mention.</summary>
    private sealed class MentionIndex
    {
        private readonly HashSet<string> _names;
        private readonly HashSet<string> _mass;
        private readonly int[] _lengths;

        public MentionIndex(IEnumerable<string> names, IEnumerable<string> massNames, bool everyoneFallback = true)
        {
            _mass = new HashSet<string>(massNames.Where(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);
            if (everyoneFallback && _mass.Count == 0) _mass.Add("Everyone");
            _mass.Add("all");
            _names = new HashSet<string>(names.Where(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);
            _names.UnionWith(_mass);
            _lengths = _names.Select(name => name.Length).Distinct().OrderDescending().ToArray();
        }

        public List<(string Text, bool IsMass)> Find(string content)
        {
            List<(string Text, bool IsMass)> matches = [];
            var index = NextCandidate(content, 0);
            if (index < 0) return matches;
            var lookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
            for (; index >= 0; index = NextCandidate(content, index + 1))
            {
                foreach (var length in _lengths)
                {
                    var end = index + 1 + length;
                    if (end > content.Length || !CanEndMentionBefore(content, end) ||
                        !lookup.TryGetValue(content.AsSpan(index + 1, length), out var name)) continue;
                    matches.Add(("@" + content.Substring(index + 1, length), _mass.Contains(name)));
                    index = end - 1;
                    break;
                }
            }
            return matches;
        }
    }

    private static int NextCandidate(string content, int start)
    {
        for (var index = content.IndexOf('@', start); index >= 0 && index + 1 < content.Length;
             index = content.IndexOf('@', index + 1))
            if ((index == 0 || CanStartMentionAfter(content[index - 1])) && !IsInsideAddress(content, index))
                return index;
        return -1;
    }

    private static bool IsInsideAddress(string content, int mentionIndex)
    {
        var tokenStart = mentionIndex;
        while (tokenStart > 0 && !char.IsWhiteSpace(content[tokenStart - 1]) &&
               content[tokenStart - 1] is not '<' and not '>') tokenStart--;
        var prefix = content.AsSpan(tokenStart, mentionIndex - tokenStart);
        var separator = prefix.LastIndexOf("://", StringComparison.Ordinal);
        if (separator > 0 && IsSchemeCharacter(prefix[separator - 1]))
        {
            var schemeStart = separator - 1;
            while (schemeStart > 0 && IsSchemeCharacter(prefix[schemeStart - 1])) schemeStart--;
            if (char.IsAsciiLetter(prefix[schemeStart])) return true;
        }
        var www = prefix.IndexOf("www.", StringComparison.OrdinalIgnoreCase);
        if (www >= 0 && (www == 0 || !IsMentionNameContinuation(prefix[www - 1]))) return true;
        var localStart = mentionIndex;
        if (localStart > tokenStart && content[localStart - 1] == '"')
        {
            localStart -= 2;
            while (localStart >= 0 && content[localStart] != '"') localStart--;
            if (localStart < 0) return false;
        }
        else
        {
            while (localStart > tokenStart && IsEmailLocalCharacter(content[localStart - 1])) localStart--;
            if (localStart == mentionIndex) return false;
        }
        var domainStart = mentionIndex + 1;
        var domainEnd = domainStart;
        while (domainEnd < content.Length &&
               (char.IsLetterOrDigit(content[domainEnd]) || content[domainEnd] is '.' or '-')) domainEnd++;
        var domain = content.AsSpan(domainStart, domainEnd - domainStart).TrimEnd('.');
        return domain.Length > 0 && char.IsLetterOrDigit(domain[0]) && char.IsLetterOrDigit(domain[^1]) &&
               domain.Contains('.');
    }

    private static bool IsSchemeCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '+' or '-' or '.';
    private static bool IsEmailLocalCharacter(char value) =>
        char.IsLetterOrDigit(value) || value is '.' or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or
            '-' or '/' or '=' or '?' or '^' or '_' or '`' or '{' or '|' or '}' or '~';
}

/// <summary>Describes a nickname or role that can be inserted as a plain-text mention.</summary>
public sealed record MentionSuggestionItem(string Name, bool IsRole)
{
    public string Mention => $"@{Name}";
    public TextValue KindText => TextValue.Resource(IsRole ? "UiRole" : "UiUser");
}
