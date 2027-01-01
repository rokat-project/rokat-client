using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

internal enum AutoModValidationField
{
    RuleName,
    Keywords,
    Patterns,
    AllowedWords,
    SpamConditions,
    MentionLimit,
    Actions,
    AlertChannel,
    Timeout,
    Explanation,
    Exemptions,
    TestContent
}

/// <summary>Reports correctable draft errors at their fields without running message matching on the UI thread.</summary>
public sealed partial class AutoModRuleEditor
{
    private bool _validationRequested;
    private bool _canApplyTimeout;
    private string? _serverRejectedPattern;
    private string? _validatedPatterns;
    private TextValue _patternError = string.Empty;

    private static readonly HashSet<string> DraftProperties =
    [
        nameof(Name), nameof(Enabled), nameof(Keywords), nameof(Patterns), nameof(AllowedWords),
        nameof(BlockMessage), nameof(SendAlert), nameof(Timeout), nameof(Explanation), nameof(AlertChannel),
        nameof(TimeoutSeconds), nameof(RepeatedText), nameof(RepeatedTextCount), nameof(RepeatedTextWindow),
        nameof(Frequency), nameof(FrequencyCount), nameof(FrequencyWindow), nameof(CrossChannel),
        nameof(CrossChannelCount), nameof(CrossChannelWindow), nameof(RepeatedCharacters),
        nameof(RepeatedCharactersCount), nameof(Links), nameof(LinkLimit), nameof(MentionLimit),
        nameof(BlockAll), nameof(DetectSeries), nameof(SeriesLimit), nameof(SeriesWindow)
    ];

    [ObservableProperty] public partial TextValue NameError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue WordsError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue PatternsError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue AllowedWordsError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue SpamError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue MentionsError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue ActionsError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue AlertError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue ExplanationError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue ExemptionsError { get; private set; } = string.Empty;

    public TextValue KeywordCount => TextValue.Resource("AutoModListCounter", Lines(Keywords).Length, 1000, 60);
    public TextValue PatternCount => TextValue.Resource("AutoModListCounter", Lines(Patterns).Length, 10, 260);
    public TextValue AllowedWordCount => TextValue.Resource("AutoModListCounter", Lines(AllowedWords).Length, 100, 60);

    public TextValue RoleCount =>
        TextValue.Resource("AutoModSelectionCounter", ExemptRoles.Count(value => value.Selected), 20);

    public TextValue ChannelCount =>
        TextValue.Resource("AutoModSelectionCounter", ExemptChannels.Count(value => value.Selected), 50);

    private bool IsRepeatedTextCountValid => RepeatedTextCount is >= 2 and <= 1000;
    private bool HasRepeatedTextCountError => IsSpam && RepeatedText && !IsRepeatedTextCountValid;
    private bool HasTimeoutNumberError => Timeout && TimeoutSeconds is not (>= 1 and <= 2419200);
    public bool HasNumberErrors => HasRepeatedTextCountError || HasTimeoutNumberError;

    public TextValue RepeatedTextCountError => HasRepeatedTextCountError
        ? TextValue.Resource("AutoModNumberRange", 2, 1000) : string.Empty;
    public TextValue TimeoutError => Timeout && _validationRequested && !_canApplyTimeout
        ? TextValue.Resource("AutoModTimeoutPermission")
        : HasTimeoutNumberError ? TextValue.Resource("AutoModNumberRange", 1, 2419200) : string.Empty;

    public bool HasErrors => ValidationErrors().Any(value => !TextValue.IsEmpty(value.Error));

    internal AutoModValidationField? FirstInvalidField =>
        ValidationErrors().FirstOrDefault(value => !TextValue.IsEmpty(value.Error)).Field;

    public bool Validate(bool canApplyTimeout)
    {
        _validationRequested = true;
        _canApplyTimeout = canApplyTimeout;
        RefreshValidation();
        return !HasErrors;
    }

    public void ApplyServerError(AppApiException error)
    {
        if (error.ServerCode != ApiErrorCodes.AutoModRegexInvalid) return;
        _validationRequested = true;
        _serverRejectedPattern = Patterns;
        PatternsError = PatternError();
        OnPropertyChanged(nameof(HasErrors));
    }

    private void RefreshValidationAndCounters()
    {
        foreach (var property in new[]
                 {
                     nameof(KeywordCount), nameof(PatternCount), nameof(AllowedWordCount),
                     nameof(RoleCount), nameof(ChannelCount)
                 }) OnPropertyChanged(property);
        OnPropertyChanged(nameof(RepeatedTextCountError));
        OnPropertyChanged(nameof(HasNumberErrors));
        if (_validationRequested) RefreshValidation();
        else
        {
            WordsError = IsCustom ? ListError(Keywords, 1000, 60) : string.Empty;
            OnPropertyChanged(nameof(TimeoutError));
            OnPropertyChanged(nameof(HasErrors));
        }
    }

    private void RefreshValidation()
    {
        NameError = string.IsNullOrWhiteSpace(Name) ? TextValue.Resource("AutoModNameRequired") :
            Name.Trim().EnumerateRunes().Count() > 100 ? TextValue.Resource("UiCharacterLimit", 100) : string.Empty;
        WordsError = IsCustom ? ListError(Keywords, 1000, 60) : string.Empty;
        PatternsError = IsCustom ? PatternError() : string.Empty;
        AllowedWordsError = IsCustom ? ListError(AllowedWords, 100, 60) : string.Empty;
        if (IsCustom && TextValue.IsEmpty(WordsError))
        {
            var words = Lines(Keywords);
            if (words.Any(value => value.Trim('*').Length == 0 || value.Trim('*').Contains('*')))
                WordsError = TextValue.Resource("AutoModWildcardInvalid");
            else if (words.Length == 0 && Lines(Patterns).Length == 0)
                WordsError = TextValue.Resource("AutoModConditionRequired");
        }

        SpamError = string.Empty;
        if (IsSpam)
        {
            if (!RepeatedText && !Frequency && !CrossChannel && !RepeatedCharacters && !Links)
                SpamError = TextValue.Resource("AutoModSpamConditionRequired");
            else if (FrequencyCount is < 2 or > 1000 ||
                     CrossChannelCount is < 2 or > 1000 || RepeatedCharactersCount is < 10 or > 1000 ||
                     LinkLimit is < 1 or > 100 || RepeatedTextWindow is < 1 or > 3600 ||
                     FrequencyWindow is < 1 or > 3600 || CrossChannelWindow is < 1 or > 3600)
                SpamError = TextValue.Resource("AutoModSpamRangeInvalid");
        }

        MentionsError = IsMentions && (MentionLimit is < 1 or > 50 || SeriesLimit is < 2 or > 1000 ||
                                       SeriesWindow is < 1 or > 3600)
            ? TextValue.Resource("AutoModMentionRangeInvalid")
            : string.Empty;
        ActionsError = !BlockMessage && !SendAlert && !Timeout
            ? TextValue.Resource("AutoModActionsRequired")
            : string.Empty;
        AlertError = SendAlert && AlertChannel is null ? TextValue.Resource("AutoModAlertRequired") : string.Empty;
        OnPropertyChanged(nameof(TimeoutError));
        ExplanationError = BlockMessage && Explanation.EnumerateRunes().Count() > 150
            ? TextValue.Resource("UiCharacterLimit", 150)
            : string.Empty;
        ExemptionsError = ExemptRoles.Count(value => value.Selected) > 20 ||
                          ExemptChannels.Count(value => value.Selected) > 50
            ? TextValue.Resource("AutoModExemptionLimit")
            : string.Empty;
        OnPropertyChanged(nameof(HasErrors));
    }

    private static TextValue ListError(string text, int maximumCount, int maximumLength)
    {
        var lines = Lines(text);
        if (lines.Length > maximumCount) return TextValue.Resource("AutoModEntryLimit", maximumCount);
        var originalLines = text.Split('\n');
        for (var index = 0; index < originalLines.Length; index++)
            if (originalLines[index].Trim().EnumerateRunes().Count() > maximumLength)
                return TextValue.Resource("AutoModLineLimit", index + 1, maximumLength);
        return string.Empty;
    }

    private TextValue PatternError()
    {
        if (_validatedPatterns != Patterns)
        {
            _validatedPatterns = Patterns;
            _patternError = ListError(Patterns, 10, 260);
            if (TextValue.IsEmpty(_patternError)) _patternError = ValidatePatterns(Patterns);
        }
        return _serverRejectedPattern == Patterns && !string.IsNullOrWhiteSpace(Patterns) && TextValue.IsEmpty(_patternError)
            ? TextValue.Resource("AutoModRegexInvalid")
            : _patternError;
    }

    [GeneratedRegex(@"\(\?([a-zA-Z-]+)(?::|\))", RegexOptions.CultureInvariant, 50)]
    private static partial Regex InlineFlagsRegex();

    private static TextValue ValidatePatterns(string text)
    {
        var lines = text.Split('\n');
        var checkedPatterns = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Length; index++)
        {
            var pattern = lines[index].Trim();
            if (pattern.Length == 0 || !checkedPatterns.Add(pattern)) continue;
            foreach (Match flags in InlineFlagsRegex().Matches(pattern))
                if (flags.Groups[1].Value.Any(c => c is not ('i' or 'm' or 's' or '-')))
                    return TextValue.Resource("AutoModRegexUnsupportedLine", index + 1);
            try
            {
                _ = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase |
                                       RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(10));
            }
            catch (NotSupportedException)
            {
                return TextValue.Resource("AutoModRegexUnsupportedLine", index + 1);
            }
            catch (ArgumentException)
            {
                return TextValue.Resource("AutoModRegexSyntaxLine", index + 1);
            }
        }
        return string.Empty;
    }

    private IEnumerable<(AutoModValidationField? Field, TextValue Error)> ValidationErrors()
    {
        yield return (AutoModValidationField.RuleName, NameError);
        yield return (AutoModValidationField.Keywords, WordsError);
        yield return (AutoModValidationField.Patterns, PatternsError);
        yield return (AutoModValidationField.AllowedWords, AllowedWordsError);
        yield return (AutoModValidationField.SpamConditions, SpamError);
        yield return (AutoModValidationField.SpamConditions, RepeatedTextCountError);
        yield return (AutoModValidationField.MentionLimit, MentionsError);
        yield return (AutoModValidationField.Actions, ActionsError);
        yield return (AutoModValidationField.AlertChannel, AlertError);
        yield return (AutoModValidationField.Timeout, TimeoutError);
        yield return (AutoModValidationField.Explanation, ExplanationError);
        yield return (AutoModValidationField.Exemptions, ExemptionsError);
    }
}
