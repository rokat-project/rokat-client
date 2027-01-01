using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Retains one rule draft independently of server refreshes and translates labelled inputs to a typed command.</summary>
public sealed partial class AutoModRuleEditor : ObservableObject
{
    private readonly string _original;
    private readonly int _originalRepeatedTextCount;
    private readonly bool _initializing = true;
    private string? _fingerprint;

    public AutoModRuleEditor(AutoModTrigger trigger, IReadOnlyList<AutoModSelection> roles,
        IReadOnlyList<AutoModSelection> channels, AutoModRuleDto? rule = null)
    {
        Trigger = rule?.Trigger ?? trigger;
        Id = rule?.Id is { } ruleId && ruleId != Guid.Empty ? ruleId : null;
        Version = rule?.Version is > 0 ? rule.Version : null;
        Name = rule?.Name ?? string.Empty;
        Enabled = rule?.Enabled ?? false;
        Keywords = string.Join('\n', rule?.Keywords ?? []);
        Patterns = string.Join('\n', rule?.RegexPatterns ?? []);
        AllowedWords = string.Join('\n', rule?.AllowList ?? []);
        ExemptRoles = [.. roles.Select(value => new AutoModSelection(value.Id, value.Name,
            rule?.ExemptRoleIds.Contains(value.Id) == true))];
        ExemptChannels = [.. channels.Select(value => new AutoModSelection(value.Id, value.Name,
            rule?.ExemptChannelIds.Contains(value.Id) == true, value.Type))];
        foreach (var id in (rule?.ExemptRoleIds ?? []).Where(id => ExemptRoles.All(value => value.Id != id)))
            ExemptRoles.Add(new AutoModSelection(id, Strings.Get("AutoModUnavailableRole"), true));
        foreach (var id in (rule?.ExemptChannelIds ?? []).Where(id => ExemptChannels.All(value => value.Id != id)))
            ExemptChannels.Add(new AutoModSelection(id, Strings.Get("AutoModUnavailableChannel"), true));
        AlertChannels = (AutoModSelection[])[.. channels.Where(value => value.Type == ChannelType.Text)];
        var block = rule?.Actions.FirstOrDefault(value => value.Kind == AutoModActionKind.BlockMessage);
        var alert = rule?.Actions.FirstOrDefault(value => value.Kind == AutoModActionKind.Alert);
        var timeout = rule?.Actions.FirstOrDefault(value => value.Kind == AutoModActionKind.Timeout);
        BlockMessage = rule is null || block is not null;
        SendAlert = alert is not null;
        Timeout = timeout is not null;
        Explanation = block?.PublicExplanation ?? string.Empty;
        TimeoutSeconds = timeout?.TimeoutSeconds ?? 600;
        AlertChannel = AlertChannels.FirstOrDefault(value => value.Id == alert?.AlertChannelId);
        if (AlertChannel is null && alert?.AlertChannelId is { } unavailableAlert)
        {
            AlertChannel = new AutoModSelection(unavailableAlert, Strings.Get("AutoModUnavailableChannel"));
            AutoModSelection[] alertChannels = [.. AlertChannels, AlertChannel];
            AlertChannels = alertChannels;
        }

        var spam = rule?.Spam ?? new AutoModSpamOptionsDto();
        RepeatedText = spam.RepeatedText;
        _originalRepeatedTextCount = spam.RepeatedTextCount;
        RepeatedTextCount = _originalRepeatedTextCount;
        RepeatedTextWindow = spam.RepeatedTextWindowSeconds;
        Frequency = spam.Frequency;
        FrequencyCount = spam.FrequencyCount;
        FrequencyWindow = spam.FrequencyWindowSeconds;
        CrossChannel = spam.CrossChannel;
        CrossChannelCount = spam.CrossChannelCount;
        CrossChannelWindow = spam.CrossChannelWindowSeconds;
        RepeatedCharacters = spam.RepeatedCharacters;
        RepeatedCharactersCount = spam.RepeatedCharactersCount;
        Links = spam.Links;
        LinkLimit = spam.LinkLimit;
        var mentions = rule?.Mentions ?? new AutoModMentionOptionsDto();
        MentionLimit = mentions.MentionLimit;
        BlockAll = mentions.BlockAll;
        DetectSeries = mentions.DetectSeries;
        SeriesLimit = mentions.SeriesLimit;
        SeriesWindow = mentions.SeriesWindowSeconds;
        foreach (var choice in ExemptRoles.Concat(ExemptChannels))
            choice.PropertyChanged += (_, _) => NotifyChanged();
        _initializing = false;
        _original = Fingerprint();
    }

    public Guid? Id { get; }
    public long? Version { get; }
    public AutoModTrigger Trigger { get; }
    public bool IsCustom => Trigger == AutoModTrigger.CustomKeywords;
    public bool IsSpam => Trigger == AutoModTrigger.SimpleSpam;
    public bool IsMentions => Trigger == AutoModTrigger.Mentions;

    public TextValue TriggerName => TextValue.Resource(AutoModPresentation.TriggerKey(Trigger));

    public ObservableCollection<AutoModSelection> ExemptRoles { get; }
    public ObservableCollection<AutoModSelection> ExemptChannels { get; }
    public IReadOnlyList<AutoModSelection> AlertChannels { get; }
    public bool IsDirty => Fingerprint() != _original;
    public event EventHandler? Changed;

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial string Keywords { get; set; }
    [ObservableProperty] public partial string Patterns { get; set; }
    [ObservableProperty] public partial string AllowedWords { get; set; }
    [ObservableProperty] public partial bool BlockMessage { get; set; }
    [ObservableProperty] public partial bool SendAlert { get; set; }
    [ObservableProperty] public partial bool Timeout { get; set; }
    [ObservableProperty] public partial string Explanation { get; set; }
    [ObservableProperty] public partial AutoModSelection? AlertChannel { get; set; }
    [ObservableProperty] public partial int? TimeoutSeconds { get; set; }
    [ObservableProperty] public partial bool RepeatedText { get; set; }
    [ObservableProperty] public partial int? RepeatedTextCount { get; set; }
    [ObservableProperty] public partial int RepeatedTextWindow { get; set; }
    [ObservableProperty] public partial bool Frequency { get; set; }
    [ObservableProperty] public partial int FrequencyCount { get; set; }
    [ObservableProperty] public partial int FrequencyWindow { get; set; }
    [ObservableProperty] public partial bool CrossChannel { get; set; }
    [ObservableProperty] public partial int CrossChannelCount { get; set; }
    [ObservableProperty] public partial int CrossChannelWindow { get; set; }
    [ObservableProperty] public partial bool RepeatedCharacters { get; set; }
    [ObservableProperty] public partial int RepeatedCharactersCount { get; set; }
    [ObservableProperty] public partial bool Links { get; set; }
    [ObservableProperty] public partial int LinkLimit { get; set; }
    [ObservableProperty] public partial int MentionLimit { get; set; }
    [ObservableProperty] public partial bool BlockAll { get; set; }
    [ObservableProperty] public partial bool DetectSeries { get; set; }
    [ObservableProperty] public partial int SeriesLimit { get; set; }
    [ObservableProperty] public partial int SeriesWindow { get; set; }

    public AutoModRuleWriteRequest ToRequest()
    {
        return new AutoModRuleWriteRequest(Guid.Empty, Version, Name.Trim(), Trigger, Enabled,
            IsCustom ? Lines(Keywords) : [], IsCustom ? Lines(Patterns) : [], IsCustom ? Lines(AllowedWords) : [],
            (Guid[])[.. ExemptRoles.Where(value => value.Selected).Select(value => value.Id)],
            (Guid[])[.. ExemptChannels.Where(value => value.Selected).Select(value => value.Id)], Actions(),
            IsSpam
                ? new AutoModSpamOptionsDto(RepeatedText,
                    !RepeatedText && !IsRepeatedTextCountValid ? _originalRepeatedTextCount : RepeatedTextCount ?? 0,
                    RepeatedTextWindow, Frequency,
                    FrequencyCount,
                    FrequencyWindow, CrossChannel, CrossChannelCount, CrossChannelWindow, RepeatedCharacters,
                    RepeatedCharactersCount, Links, LinkLimit)
                : null,
            IsMentions
                ? new AutoModMentionOptionsDto(MentionLimit, BlockAll, DetectSeries, SeriesLimit, SeriesWindow)
                : null);
    }

    private List<AutoModActionDto> Actions()
    {
        var result = new List<AutoModActionDto>(3);
        if (BlockMessage)
            result.Add(new AutoModActionDto(AutoModActionKind.BlockMessage,
                string.IsNullOrWhiteSpace(Explanation) ? null : Explanation.Trim()));
        if (SendAlert) result.Add(new AutoModActionDto(AutoModActionKind.Alert, AlertChannelId: AlertChannel?.Id));
        if (Timeout) result.Add(new AutoModActionDto(AutoModActionKind.Timeout, TimeoutSeconds: TimeoutSeconds ?? 0));
        return result;
    }

    private static string[] Lines(string value)
    {
        return [.. value.Split(['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)];
    }

    internal string Fingerprint()
    {
        return _fingerprint ??= JsonSerializer.Serialize(ToRequest(),
            RokatDesktopJsonContext.Default.AutoModRuleWriteRequest);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_initializing && DraftProperties.Contains(e.PropertyName ?? string.Empty)) NotifyChanged();
    }

    private void NotifyChanged()
    {
        _fingerprint = null;
        OnPropertyChanged(nameof(IsDirty));
        RefreshValidationAndCounters();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Presents a server-authorized named choice without making the editor depend on unrelated role-management rights.</summary>
public sealed partial class AutoModSelection(Guid id, string name, bool selected = false, ChannelType? type = null)
    : ObservableObject
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public ChannelType? Type { get; } = type;
    [ObservableProperty] public partial bool Selected { get; set; } = selected;
}

/// <summary>Explains a rule category in the creation picker while retaining its typed trigger identity.</summary>
public sealed record AutoModTriggerOption(AutoModTrigger Value, TextValue Name)
{
    public TextValue Description => TextValue.Resource(Value switch
    {
        AutoModTrigger.CustomKeywords => "AutoModWorkspaceKeywordsHelp",
        AutoModTrigger.SimpleSpam => "AutoModWorkspaceSpamHelp",
        _ => "AutoModWorkspaceMentionsHelp"
    });
}
