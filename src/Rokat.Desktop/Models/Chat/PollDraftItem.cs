using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Owns poll form fields and validates Unicode limits and local closing-time choices before submission.</summary>
public sealed partial class PollDraftItem : ObservableObject
{
    private bool _showValidation;

    public PollDraftItem()
    {
        Options.CollectionChanged += OnOptionsChanged;
        foreach (var option in Options) option.PropertyChanged += OnOptionChanged;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuestionError), nameof(QuestionErrorText))]
    public partial string? QuestionErrorKey { get; private set; }
    public bool HasQuestionError => QuestionErrorKey is not null;
    public TextValue QuestionErrorText => FieldError(QuestionErrorKey, QuestionLimit);
    public bool HasFieldErrors => HasQuestionError || Options.Any(option => option.HasError);

    internal static TextValue FieldError(string? key, int limit) => key switch
    {
        "UiCharacterLimit" => TextValue.Resource(key, limit),
        null => string.Empty,
        _ => TextValue.Resource(key)
    };

    private void OnOptionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (PollDraftOptionItem option in e.OldItems) option.PropertyChanged -= OnOptionChanged;
        if (e.NewItems is not null)
            foreach (PollDraftOptionItem option in e.NewItems)
            {
                option.PropertyChanged -= OnOptionChanged;
                option.PropertyChanged += OnOptionChanged;
            }
        if (_showValidation) RefreshValidation();
        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(CanAddOption));
        OnPropertyChanged(nameof(CanRemoveOption));
        OnPropertyChanged(nameof(OptionCountText));
    }

    private void OnOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PollDraftOptionItem.Text)) return;
        if (_showValidation) RefreshValidation();
        else if (sender is PollDraftOptionItem option)
            option.ErrorKey = option.Text.Trim().EnumerateRunes().Count() > OptionLimit ? "UiCharacterLimit" : null;
        OnPropertyChanged(nameof(Options));
    }

    partial void OnQuestionChanged(string value)
    {
        if (_showValidation) RefreshValidation();
    }

    private bool RefreshValidation()
    {
        var question = Question.Trim();
        QuestionErrorKey = question.Length == 0 ? "PollQuestionRequired" :
            question.EnumerateRunes().Count() > QuestionLimit ? "UiCharacterLimit" : null;
        var counts = Options.Select(option => option.Text.Trim())
            .Where(text => text.Length > 0).GroupBy(text => text, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var option in Options)
        {
            var text = option.Text.Trim();
            option.ErrorKey = text.Length == 0 ? "PollOptionRequired" :
                text.EnumerateRunes().Count() > OptionLimit ? "UiCharacterLimit" :
                counts[text] > 1 ? "PollOptionDuplicate" : null;
        }
        return !HasFieldErrors;
    }

    public const int QuestionLimit = 500;
    public const int OptionLimit = 100;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuestionCount))]
    [NotifyPropertyChangedFor(nameof(ShowQuestionCount))]
    public partial string Question { get; set; } = string.Empty;
    public string QuestionCount => $"{Question.Trim().EnumerateRunes().Count()} / {QuestionLimit}";
    public bool ShowQuestionCount => Question.Trim().EnumerateRunes().Count() >= QuestionLimit * 0.8;
    [ObservableProperty] public partial bool Multiple { get; set; }
    [ObservableProperty] public partial bool Anonymous { get; set; }
    [ObservableProperty] public partial bool AllowChange { get; set; } = true;
    [ObservableProperty] public partial bool AllowWithdrawal { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsSummary))]
    public partial int ResultsMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuration), nameof(HasDate), nameof(HasDeadline), nameof(SettingsSummary))]
    public partial int DeadlineMode { get; set; }

    [ObservableProperty] public partial decimal DurationMinutes { get; set; } = 60;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomDuration))]
    public partial int DurationPresetIndex { get; set; } = 2;

    [ObservableProperty] public partial DateTimeOffset? CloseDate { get; set; } = DateTimeOffset.Now.AddDays(1);
    [ObservableProperty] public partial TimeSpan? CloseTime { get; set; } = TimeSpan.FromHours(18);
    public bool HasCustomDuration => DurationPresetIndex == 7;

    public DateTime? CalendarCloseDate
    {
        get => CloseDate?.Date;
        set => CloseDate = value is { } date
            ? new DateTimeOffset(DateTime.SpecifyKind(date.Date, DateTimeKind.Local))
            : null;
    }

    public decimal? CloseHour
    {
        get => CloseTime is { } time ? time.Hours : null;
        set => CloseTime = value is >= 0 and <= 23
            ? TimeSpan.FromHours((double)decimal.Truncate(value.Value)) + TimeSpan.FromMinutes(CloseTime?.Minutes ?? 0)
            : null;
    }

    public decimal? CloseMinute
    {
        get => CloseTime is { } time ? time.Minutes : null;
        set => CloseTime = value is >= 0 and <= 59
            ? TimeSpan.FromHours(CloseTime?.Hours ?? 0) + TimeSpan.FromMinutes((double)decimal.Truncate(value.Value))
            : null;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CloseDate):
                OnPropertyChanged(nameof(CalendarCloseDate));
                break;
            case nameof(CloseTime):
                OnPropertyChanged(nameof(CloseHour));
                OnPropertyChanged(nameof(CloseMinute));
                break;
        }

        base.OnPropertyChanged(e);
    }

    partial void OnDurationPresetIndexChanged(int value)
    {
        if (value is >= 0 and < 7) DurationMinutes = new[] { 15, 30, 60, 360, 720, 1440, 10080 }[value];
    }

    public bool HasDuration => DeadlineMode == 1;
    public bool HasDate => DeadlineMode == 2;
    public bool HasDeadline => HasDuration || HasDate;
    public TextValue SettingsSummary => TextValue.Resource((ResultsMode, DeadlineMode == 0) switch
    {
        (1, true) => "PollSummaryAfterVoteNoDeadline",
        (2, true) => "PollSummaryAfterCloseNoDeadline",
        (_, true) => "PollSummaryImmediateNoDeadline",
        (1, false) => "PollSummaryAfterVoteDeadline",
        (2, false) => "PollSummaryAfterCloseDeadline",
        _ => "PollSummaryImmediateDeadline"
    });
    public TextValue OptionCountText => TextValue.Resource("PollOptionCount", Options.Count);
    public string TimeZoneLabel => TimeZoneInfo.Local.DisplayName;
    public ObservableCollection<PollDraftOptionItem> Options { get; } = [new(), new()];
    public bool CanAddOption => Options.Count < 10;
    public bool CanRemoveOption => Options.Count > 2;

    /// <summary>Ignores inactive deadline fields and automatic date defaults when deciding whether to keep a form.</summary>
    public bool HasChanges => !string.IsNullOrWhiteSpace(Question) ||
                              Options.Count != 2 || Options.Any(option => !string.IsNullOrWhiteSpace(option.Text)) ||
                              Multiple || Anonymous || !AllowChange || !AllowWithdrawal ||
                              ResultsMode != 0 || DeadlineMode != 0;

    [RelayCommand]
    private void AddOption()
    {
        if (!CanAddOption) return;

        Options.Add(new PollDraftOptionItem());
    }

    [RelayCommand]
    private void RemoveOption(PollDraftOptionItem? option)
    {
        if (!(CanRemoveOption && option is not null)) return;

        Options.Remove(option);
    }

    internal void MoveOption(PollDraftOptionItem option, int destination) =>
        MoveOption(Options.IndexOf(option), destination);

    internal void MoveOptionByOffset(PollDraftOptionItem option, int offset)
    {
        var source = Options.IndexOf(option);
        MoveOption(source, source + offset);
    }

    private void MoveOption(int source, int destination)
    {
        if (source < 0 || destination < 0 || destination >= Options.Count || source == destination) return;
        Options.Move(source, destination);
    }

    public PollInput Build()
    {
        _showValidation = true;
        if (!RefreshValidation()) throw new PollDraftValidationException("PollInvalidFields");
        var question = Question.Trim();
        var options = Options.Select(option => option.Text.Trim()).ToArray();
        if (options.Length is < 2 or > 10)
            throw new PollDraftValidationException("PollInvalidFields");
        DateTimeOffset? closesAt = null;
        int? duration = null;
        switch (DeadlineMode)
        {
            case 1:
                if (DurationMinutes is < 1 or > int.MaxValue / 60)
                    throw new PollDraftValidationException("PollInvalidDeadline");
                duration = checked((int)(DurationMinutes * 60));
                break;
            case 2:
                {
                    if (CloseDate is not { } date || CloseTime is not { } time || time < TimeSpan.Zero ||
                        time >= TimeSpan.FromDays(1))
                        throw new PollDraftValidationException("PollInvalidDeadline");
                    var local = DateTime.SpecifyKind(date.Date + time, DateTimeKind.Unspecified);
                    if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
                        throw new PollDraftValidationException("PollAmbiguousDeadline");
                    closesAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();
                    if (closesAt <= DateTimeOffset.UtcNow) throw new PollDraftValidationException("PollInvalidDeadline");
                    break;
                }
        }

        return new PollInput(question, options, Multiple, Anonymous, AllowChange, AllowWithdrawal,
            (PollResultsVisibility)ResultsMode, closesAt, duration);
    }

    public void Reset()
    {
        _showValidation = false;
        QuestionErrorKey = null;
        Question = string.Empty;
        Multiple = Anonymous = false;
        AllowChange = AllowWithdrawal = true;
        ResultsMode = DeadlineMode = 0;
        foreach (var option in Options) option.PropertyChanged -= OnOptionChanged;
        Options.Clear();
        Options.Add(new PollDraftOptionItem());
        Options.Add(new PollDraftOptionItem());
    }
}
