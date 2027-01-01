using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps independent moderation work responsive and defers realtime refreshes until mutation drafts are safe.</summary>
public sealed partial class AutoModerationViewModel
{
    private readonly AutoModOperationTracker _operations = new();
    private CancellationTokenSource? _exportCancellation;
    private Guid? _pendingFeedbackTarget;

    [ObservableProperty] public partial bool StatusIsError { get; private set; }
    [ObservableProperty] public partial bool HasRemoteChanges { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRuleFooter))]
    public partial bool JournalPane { get; private set; }

    [ObservableProperty] public partial bool ShowFeedbackDiscardConfirmation { get; private set; }
    [ObservableProperty] public partial TextValue FilterError { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue TestError { get; private set; } = string.Empty;
    public bool IsLoading => HasOperation(AutoModOperation.Loading);
    public bool IsRuleBusy => HasOperation(AutoModOperation.Rule) || IsLoading;
    public bool IsJournalBusy => HasOperation(AutoModOperation.Journal) || IsLoading;
    public bool ShowJournalEmptyState => !IsJournalBusy && !HasEvents && _journal is { Loaded: true, ReadFailed: false };
    public bool IsExporting => HasOperation(AutoModOperation.Export);
    public bool CanSelectRule => CanEdit && !ShowDiscardConfirmation && !ShowDeleteConfirmation;
    public bool CanSaveRule => CanSelectRule && Editor is { HasNumberErrors: false } editor &&
                               TextValue.IsEmpty(editor.WordsError) &&
                               (editor.Id is null || editor.IsDirty);
    public bool CanDeleteRule => CanSelectRule && Editor?.Id is not null;
    public bool CanConfirmRuleDelete => CanEdit && ShowDeleteConfirmation && Editor?.Id is not null;
    public bool HasRuleQuotaRoom => HasRuleQuota(NewType?.Value ?? AutoModTrigger.CustomKeywords);
    public bool CanCreateRule => CanSelectRule && HasRuleQuotaRoom;
    public bool CanCopyRule => CanSelectRule && Editor is { } editor && HasRuleQuota(editor.Trigger);
    public bool CanTest => CanSelectRule && Editor is { HasNumberErrors: false } && TestChannel is not null;
    public bool CanExport => CanReadJournal && !IsLoading && !IsExporting && !HasUnappliedFilters;

    public bool HasFeedbackChanges => SelectedEvent is { } item &&
                                      (FalsePositive != item.FalsePositive ||
                                       FeedbackComment.Trim() != (item.Comment ?? string.Empty));

    public bool CanSaveFeedback => CanRead && HasFeedbackChanges;
    public bool HasTestChannels => Channels.Count > 0;

    public string DeleteRuleName =>
        Rules.FirstOrDefault(value => value.Id == Editor?.Id)?.Name ?? Editor?.Name ?? string.Empty;

    public bool HasUnappliedFilters
    {
        get
        {
            if (_journal.AppliedQuery is null) return false;
            try
            {
                return BuildQuery() != _journal.AppliedQuery with { Cursor = null, Limit = 30 };
            }
            catch (ArgumentException)
            {
                return true;
            }
        }
    }

    internal event Action<AutoModValidationField>? ValidationFailed;

    [RelayCommand]
    private void ShowRules()
    {
        JournalPane = false;
    }

    [RelayCommand]
    private void ShowJournal()
    {
        JournalPane = true;
    }

    [RelayCommand]
    private void CancelExport()
    {
        _exportCancellation?.Cancel();
    }

    [RelayCommand]
    private async Task ConfirmFeedbackDiscardAsync()
    {
        var target = _pendingFeedbackTarget;
        _pendingFeedbackTarget = null;
        ShowFeedbackDiscardConfirmation = false;
        if (target.HasValue) await LoadEventDetailsAsync(target.Value);
    }

    [RelayCommand]
    private void CancelFeedbackDiscard()
    {
        _pendingFeedbackTarget = null;
        ShowFeedbackDiscardConfirmation = false;
    }

    [RelayCommand]
    private Task ReloadDetailsAsync()
    {
        return SelectedEvent is { } current
            ? OpenEventByIdAsync(current.Id)
            : Task.CompletedTask;
    }

    private bool HasOperation(AutoModOperation operation)
    {
        return _operations.Contains(operation);
    }

    private bool HasRuleQuota(AutoModTrigger trigger)
    {
        return Rules.Count(rule => rule.Trigger == trigger) <
               (trigger == AutoModTrigger.CustomKeywords
                   ? _maximumCustomRules
                   : 1);
    }

    private void SetFeedback(TextValue value, bool isError)
    {
        StatusIsError = isError;
        Status = value;
    }

    private void NotifyOperationState()
    {
        Busy = _operations.Any;

        foreach (var property in new[]
                 {
                     nameof(IsLoading), nameof(IsRuleBusy), nameof(IsJournalBusy), nameof(ShowJournalEmptyState),
                     nameof(IsExporting), nameof(CanEdit), nameof(CanRead),
                     nameof(CanSelectRule), nameof(CanSaveRule), nameof(CanDeleteRule), nameof(CanConfirmRuleDelete),
                     nameof(HasRuleQuotaRoom), nameof(CanCreateRule), nameof(CanCopyRule), nameof(CanTest),
                     nameof(CanExport), nameof(CanSaveFeedback),
                     nameof(HasUnappliedFilters)
                 }) OnPropertyChanged(property);
        SaveRuleCommand.NotifyCanExecuteChanged();
        NewRuleCommand.NotifyCanExecuteChanged();
        CreateSelectedRuleCommand.NotifyCanExecuteChanged();
        CopyRuleCommand.NotifyCanExecuteChanged();
        PrepareDeleteCommand.NotifyCanExecuteChanged();
        DeleteRuleCommand.NotifyCanExecuteChanged();
        TestCommand.NotifyCanExecuteChanged();
        SaveFeedbackCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }

    private async Task<bool> RunOperationAsync(Func<Task> action, AutoModOperation operation,
        bool clearFeedback = true)
    {
        if (_disposed || !_operations.TryStart(operation)) return false;

        NotifyOperationState();
        if (clearFeedback) SetFeedback(string.Empty, false);
        try
        {
            await action();
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested ||
                                                 operation == AutoModOperation.Export)
        {
            if (!_disposed && operation == AutoModOperation.Export)
                SetFeedback(TextValue.Resource("AutoModExportCancelled"), false);
            return false;
        }
        catch (Exception error)
        {
            if (_disposed) return false;
            _logger.WriteSafeFailure(error, "AutoMod administration");
            if (operation == AutoModOperation.Rule && error is AppApiException apiError)
            {
                Editor?.ApplyServerError(apiError);
                if (Editor?.HasErrors == true) ReportValidationFailure(Editor.FirstInvalidField);
            }

            SetFeedback(error is AppApiException
            { ServerCode: not ApiErrorCodes.AutoModRegexInvalid, PublicExplanation: { Length: > 0 } explanation }
                ? TextValue.Raw(explanation)
                : ModerationFeedback.ForException(error,
                    error is ArgumentException ? "AutoModInvalidFilter" : "UiActionFailed"), true);
            return false;
        }
        finally
        {
            var refresh = _operations.Finish(operation, _disposed);

            if (!_disposed)
            {
                RefreshAccess();
                NotifyOperationState();
                if (refresh) _ = InitializeAsync();
            }
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SelectedEvent):
                OnSelectedEventChanged();
                break;
            case nameof(Busy):
                OnPropertyChanged(nameof(CanEdit));
                OnPropertyChanged(nameof(CanRead));
                OnPropertyChanged(nameof(CanChangeEnabled));
                break;
            case nameof(TestContent) or nameof(TestRepeatedAttempts) or nameof(TestPublications)
                or nameof(TestDistinctScopes) or nameof(TestSeriesMentions):
                InvalidatePreview();
                break;
            case nameof(ShowDiscardConfirmation) or nameof(ShowDeleteConfirmation) or nameof(NewType):
                NotifyOperationState();
                break;
            case nameof(TestChannel):
                InvalidatePreview();
                NotifyOperationState();
                break;
            case nameof(FalsePositive) or nameof(FeedbackComment):
                NotifyFeedbackChanged();
                break;
            case nameof(FilterMember) or nameof(FilterRule) or nameof(FilterType) or nameof(FilterAction)
                or nameof(FilterFrom) or nameof(FilterTo):
                NotifyFilterChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }

    private void NotifyFeedbackChanged()
    {
        OnPropertyChanged(nameof(HasFeedbackChanges));
        OnPropertyChanged(nameof(HasDraftChanges));
        OnPropertyChanged(nameof(CanSaveFeedback));
        SaveFeedbackCommand.NotifyCanExecuteChanged();
    }

    private void NotifyFilterChanged()
    {
        FilterError = string.Empty;
        OnPropertyChanged(nameof(HasUnappliedFilters));
        OnPropertyChanged(nameof(HasAppliedFilters));
        OnPropertyChanged(nameof(CanExport));
        ExportCommand.NotifyCanExecuteChanged();
    }
}
