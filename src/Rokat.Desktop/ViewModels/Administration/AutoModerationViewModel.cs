using Rokat.Desktop.Infrastructure.Shell;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns moderation drafts, preview-only evaluation and permission-filtered paginated history for one server.</summary>
public sealed partial class AutoModerationViewModel : ObservableObject, IDisposable
{
    private readonly AdministrationClient _client;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AutoModCommandAttempt _attempt = new();
    private readonly List<AutoModSelection> _roles = [];
    private readonly List<AutoModSelection> _channels = [];
    private readonly OrderedDictionary<Guid, AutoModSelection> _members = [];
    public ObservableCollection<AutoModSelection> RuleFilters { get; } = [];
    private int _maximumCustomRules = 6;
    private Action? _pendingDraftAction;
    private AutoModRuleDeleteRequest? _deleteAttempt;
    private Guid? _deleteRuleId;
    private AutoModFalsePositiveRequest? _feedbackAttempt;
    private Guid? _feedbackEventId;
    private bool _disposed;
    private readonly AutoModJournalState _journal = new();

    public AutoModerationViewModel(AdministrationClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
        NewType = Types[0];
        _client.StateChanged += OnAccessChanged;
    }

    private ObservableCollection<AutoModRuleDto> Rules { get; } = [];
    public ObservableCollection<AutoModEventDto> Events => _journal.Events;

    public IReadOnlyList<AutoModTriggerOption> Types { get; } =
    [
        new(AutoModTrigger.CustomKeywords, TextValue.Resource("AutoModCustom")),
        new(AutoModTrigger.SimpleSpam, TextValue.Resource("AutoModSpam")),
        new(AutoModTrigger.Mentions, TextValue.Resource("AutoModMentions"))
    ];

    public IReadOnlyList<AutoModActionOption> ActionFilters { get; } =
    [
        new(AutoModActionKind.BlockMessage, TextValue.Resource("AutoModBlock")),
        new(AutoModActionKind.Alert, TextValue.Resource("AutoModAlert")),
        new(AutoModActionKind.Timeout, TextValue.Resource("MemberTimeoutApply"))
    ];

    public IReadOnlyList<AutoModSelection> Channels =>
        (AutoModSelection[])[.. _channels.Where(value => value.Type != ChannelType.Category)];

    public IReadOnlyList<AutoModSelection> MemberFilters => _members.Values;

    public bool CanManage => !_disposed && _client.CanOpenPanel &&
                             _client.Permissions.HasFlag(ChannelPermission.ManageAutoMod);

    public bool CanReadJournal => CanManage;

    public bool CanSetTimeout => _client.Permissions.HasFlag(ChannelPermission.ModerateMembers);
    public bool CanEdit => CanManage && !IsRuleBusy;
    public bool CanRead => CanReadJournal && !IsJournalBusy;
    public bool HasMoreEvents => _journal.NextCursor is not null;
    public bool HasEditor => Editor is not null;
    public bool HasRules => Rules.Count > 0;
    public bool HasEvents => Events.Count > 0;
    public bool HasDetails => SelectedEvent is not null;

    [RelayCommand]
    private void DismissStatus()
    {
        Status = string.Empty;
        StatusIsError = false;
    }
    public bool HasRuleDraftChanges => Editor?.IsDirty == true;
    public bool HasDraftChanges => HasRuleDraftChanges || HasFeedbackChanges;
    private Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task>, Task>? _exportDestinationPicker;

    [ObservableProperty] public partial bool Busy { get; private set; }
    [ObservableProperty] public partial TextValue Status { get; private set; } = string.Empty;
    [ObservableProperty] public partial AutoModRuleEditor? Editor { get; private set; }
    [ObservableProperty] public partial AutoModTriggerOption? NewType { get; set; }
    [ObservableProperty] public partial bool ShowDiscardConfirmation { get; private set; }
    [ObservableProperty] public partial bool ShowDeleteConfirmation { get; private set; }
    [ObservableProperty] public partial AutoModSelection? TestChannel { get; set; }
    [ObservableProperty] public partial string TestContent { get; set; } = string.Empty;
    [ObservableProperty] public partial int TestRepeatedAttempts { get; set; }
    [ObservableProperty] public partial int TestPublications { get; set; }
    [ObservableProperty] public partial int TestDistinctScopes { get; set; }
    [ObservableProperty] public partial int TestSeriesMentions { get; set; }
    [ObservableProperty] public partial string TestResult { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FilterUserId { get; set; } = string.Empty;
    [ObservableProperty] public partial string FilterRuleId { get; set; } = string.Empty;
    [ObservableProperty] public partial AutoModSelection? FilterMember { get; set; }
    [ObservableProperty] public partial AutoModSelection? FilterRule { get; set; }
    [ObservableProperty] public partial AutoModTriggerOption? FilterType { get; set; }
    [ObservableProperty] public partial AutoModActionOption? FilterAction { get; set; }
    [ObservableProperty] public partial DateTimeOffset? FilterFrom { get; set; }
    [ObservableProperty] public partial DateTimeOffset? FilterTo { get; set; }
    [ObservableProperty] public partial AutoModEventDto? SelectedEvent { get; private set; }
    [ObservableProperty] public partial bool FalsePositive { get; set; }
    [ObservableProperty] public partial string FeedbackComment { get; set; } = string.Empty;

    public Task InitializeAsync(bool preserveDraft = true)
    {
        return RunAsync(async () =>
        {
            RefreshAccess();
            if (CanManage)
            {
                var catalog =
                    await ExecuteAsync((api, address, token, ct) => api.GetAutoModCatalogAsync(address, token, ct));
                if (!CanManage) return;
                ApplyConfirmedSettings(catalog.Settings);
                _maximumCustomRules = catalog.MaximumCustomRules;
                _roles.Clear();
                _roles.AddRange((catalog.Roles ?? []).Select(value => new AutoModSelection(value.Id, value.Name)));
                _channels.Clear();
                _channels.AddRange((catalog.Channels ?? [])
                    .Select(value => new AutoModSelection(value.Id, value.Name, type: value.Type)));
                OnPropertyChanged(nameof(Channels));
                var testChannels = Channels;
                TestChannel = testChannels.FirstOrDefault(value => value.Id == TestChannel?.Id) ??
                              (testChannels is [var first, ..] ? first : null);
                await ReloadRulesAsync();
                if (Editor?.Id is { } currentId && (!preserveDraft || !Editor.IsDirty))
                {
                    if (Rules.FirstOrDefault(value => value.Id == currentId) is { } current) SetEditor(current);
                    else ClearEditor();
                }
            }

            if (CanReadJournal)
            {
                var directory = await _client.ExecuteAsync(
                    (api, address, token, ct) => ((IAppApi)api).GetMembersAsync(address, token, ct), _lifetime.Token);
                if (!CanReadJournal) return;
                var selectedMember = FilterMember?.Id;
                _members.Clear();
                foreach (var group in directory.Groups)
                    foreach (var member in group.Members)
                        _members.TryAdd(member.UserId, new AutoModSelection(member.UserId, member.DisplayName));
                OnPropertyChanged(nameof(MemberFilters));
                FilterMember = selectedMember is { } id ? _members.GetValueOrDefault(id) : null;
                await LoadEventsCoreAsync(false);
                if (SelectedEvent is { } selected && (!preserveDraft || !HasFeedbackChanges))
                {
                    var sourceAccessVersion = _journal.SourceAccessVersion;
                    var refreshed = await ExecuteAsync((api, address, token, ct) =>
                        api.GetAutoModEventAsync(address, token, selected.Id, ct));
                    if (CanReadJournal && sourceAccessVersion == _journal.SourceAccessVersion)
                    {
                        SelectedEvent = refreshed;
                        FalsePositive = refreshed.FalsePositive;
                        FeedbackComment = refreshed.Comment ?? string.Empty;
                    }
                }
            }

            HasRemoteChanges = false;
            NotifyLists();
        }, AutoModOperation.Loading, false);
    }

    [RelayCommand]
    private Task RefreshAsync()
    {
        SetFeedback(string.Empty, false);
        return InitializeAsync();
    }

    [RelayCommand(CanExecute = nameof(CanCreateRule))]
    private void NewRule()
    {
        RequestDraftChange(() =>
            OpenEditor(null, NewType?.Value ?? AutoModTrigger.CustomKeywords));
    }

    [RelayCommand]
    private void ResetEditor()
    {
        RequestDraftChange(() =>
            SetEditor(Rules.FirstOrDefault(value => value.Id == Editor?.Id),
                Editor?.Trigger ?? AutoModTrigger.CustomKeywords));
    }

    public Task OpenEventByIdAsync(Guid eventId)
    {
        if (!CanReadJournal || eventId == Guid.Empty) return Task.CompletedTask;
        JournalPane = true;
        if (!HasFeedbackChanges) return LoadEventDetailsAsync(eventId);

        JournalFiltersOpen = false;
        JournalDetailsOpen = true;
        _pendingFeedbackTarget = eventId;
        ShowFeedbackDiscardConfirmation = true;
        return Task.CompletedTask;
    }

    private Task<bool> LoadEventDetailsAsync(Guid eventId)
    {
        return RunAsync(async () =>
        {
            var sourceAccessVersion = _journal.SourceAccessVersion;
            var item =
                await ExecuteAsync((api, address, token, ct) => api.GetAutoModEventAsync(address, token, eventId, ct));
            if (!CanReadJournal || sourceAccessVersion != _journal.SourceAccessVersion) return;
            SelectedEvent = item;
            JournalFiltersOpen = false;
            JournalDetailsOpen = true;
            FalsePositive = item.FalsePositive;
            FeedbackComment = item.Comment ?? string.Empty;
        }, AutoModOperation.Journal);
    }

    public void HandleRealtimeNotice()
    {
        // New events must not reset journal pagination, selection or a rule draft under the user's cursor.
        if (!_disposed && (CanManage || CanReadJournal)) HasRemoteChanges = true;
    }

    /// <summary>Drops cached source text immediately when channel access changes, including replies already in flight.</summary>
    public void InvalidateSourceAccess()
    {
        _journal.AdvanceSourceAccessVersion();
        _exportCancellation?.Cancel();
        if (SelectedEvent is { } selected) SelectedEvent = AutoModJournalState.HideSource(selected);
        _journal.HideSources();
        HasRemoteChanges = true;
        NotifyLists();
    }

    public void BeginKeywordDraft(string text)
    {
        JournalPane = false;
        if (!HasRuleQuota(AutoModTrigger.CustomKeywords))
        {
            SetFeedback(TextValue.Resource("AutoModQuotaReached"), true);
            return;
        }

        RequestDraftChange(() =>
        {
            OpenEditor(null);
            Editor!.Name = Strings.Get("AutoModRuleFromMessage");
            Editor.Keywords = text;
            Editor.Enabled = false;
        });
    }

    [RelayCommand]
    private void OpenRule(AutoModRuleDto? rule)
    {
        if (rule is null) return;
        if (Editor?.Id == rule.Id)
        {
            RuleEditorOpen = true;
            return;
        }

        RequestDraftChange(() => OpenEditor(rule));
    }

    [RelayCommand(CanExecute = nameof(CanCopyRule))]
    private void CopyRule()
    {
        RequestDraftChange(() =>
        {
            if (Editor is null) return;
            var request = Editor.ToRequest();
            OpenEditor(new AutoModRuleDto(Guid.Empty, request.Name, 0, request.Trigger, false, Guid.Empty,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, request.Keywords, request.RegexPatterns,
                request.AllowList, request.ExemptRoleIds, request.ExemptChannelIds, request.Actions,
                request.Spam, request.Mentions));
        });
    }

    [RelayCommand]
    private void ConfirmDiscard()
    {
        var action = _pendingDraftAction;
        _pendingDraftAction = null;
        ShowDiscardConfirmation = false;
        action?.Invoke();
    }

    [RelayCommand]
    private void CancelDiscard()
    {
        _pendingDraftAction = null;
        ShowDiscardConfirmation = false;
    }

    [RelayCommand(CanExecute = nameof(CanSaveRule))]
    private Task<bool> SaveRuleAsync()
    {
        return RunAsync(async () =>
        {
            if (!CanManage || Editor is null) return;
            var editor = Editor;
            if (!ValidateDraft()) return;
            var draft = editor.ToRequest();
            var command = _attempt.Prepare(draft);
            var result = await ExecuteAsync((api, address, token, ct) =>
                api.SaveAutoModRuleAsync(address, token, editor.Id, command, ct));
            _attempt.Confirm(command.RequestId);
            if (!CanManage || !ReferenceEquals(Editor, editor)) return;
            await ReloadRulesAsync();
            SetEditor(result);
            SetFeedback(TextValue.Resource("UiChangesSaved"), false);
        });
    }

    [RelayCommand(CanExecute = nameof(CanDeleteRule))]
    private void PrepareDelete()
    {
        ShowDeleteConfirmation = Editor?.Id is not null;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        ShowDeleteConfirmation = false;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmRuleDelete))]
    private Task<bool> DeleteRuleAsync()
    {
        return RunAsync(async () =>
        {
            if (!CanManage || Editor?.Id is not { } id || Editor.Version is not { } version) return;
            if (_deleteRuleId != id || _deleteAttempt?.ExpectedVersion != version)
            {
                _deleteRuleId = id;
                _deleteAttempt = new AutoModRuleDeleteRequest(Guid.NewGuid(), version);
            }

            await ExecuteAsync(async (api, address, token, ct) =>
            {
                await api.DeleteAutoModRuleAsync(address, token, id, _deleteAttempt!, ct);
                return true;
            });
            _deleteAttempt = null;
            ShowDeleteConfirmation = false;
            await ReloadRulesAsync();
            ClearEditor();
            Status = TextValue.Resource("AutoModDeleted");
        });
    }

    [RelayCommand(CanExecute = nameof(CanTest))]
    private Task<bool> TestAsync()
    {
        return RunAsync(async () =>
        {
            TestError = string.Empty;
            TestResult = string.Empty;
            if (!CanManage || Editor is null || TestChannel is null) return;
            if (!ValidateDraft(true)) return;
            if (TestContent.Length > 4000 || TestRepeatedAttempts < 0 || TestPublications < 0 ||
                TestDistinctScopes < 0 ||
                TestSeriesMentions < 0)
            {
                TestError = TextValue.Resource("AutoModTestInvalid");
                ReportValidationFailure(AutoModValidationField.TestContent);
                return;
            }

            var draft = Editor.ToRequest();
            var result = await ExecuteAsync((api, address, token, ct) => api.TestAutoModAsync(address, token,
                new AutoModTestRequest(TestChannel.Id, TestContent, Draft: draft,
                    Context: new AutoModTestContextDto(TestRepeatedAttempts, TestPublications, TestDistinctScopes,
                        TestSeriesMentions)), ct));
            TestResult = Strings.Get(result.Blocked ? "AutoModTestBlocked" : "AutoModTestPassed") +
                         (result.Matches.Count == 0
                             ? string.Empty
                             : "\n" + string.Join('\n', result.Matches.Select(value =>
                                 value.RuleName + ": " + AutoModPresentation.Reason(value.Reason)))) +
                         (result.Actions.Count == 0
                             ? string.Empty
                             : "\n" + string.Join(", ", result.Actions.Select(value =>
                                 Strings.Get(AutoModPresentation.ActionKey(value.Kind)))));
        });
    }

    [RelayCommand]
    private Task<bool> FilterEventsAsync()
    {
        return RunAsync(async () =>
        {
            await LoadEventsCoreAsync(false);
            if (CanReadJournal) JournalFiltersOpen = false;
        }, AutoModOperation.Journal);
    }

    [RelayCommand]
    private Task<bool> MoreEventsAsync()
    {
        return RunAsync(() => LoadEventsCoreAsync(true), AutoModOperation.Journal);
    }

    [RelayCommand]
    private Task<bool> ClearFiltersAsync()
    {
        FilterUserId = FilterRuleId = string.Empty;
        FilterMember = FilterRule = null;
        FilterType = null;
        FilterAction = null;
        FilterFrom = FilterTo = null;
        return RunAsync(() => LoadEventsCoreAsync(false), AutoModOperation.Journal);
    }

    [RelayCommand]
    private Task OpenEventAsync(AutoModEventDto? value)
    {
        return value is null ? Task.CompletedTask : OpenEventByIdAsync(value.Id);
    }

    [RelayCommand(CanExecute = nameof(CanSaveFeedback))]
    private Task<bool> SaveFeedbackAsync()
    {
        return RunAsync(async () =>
        {
            if (!CanReadJournal || SelectedEvent is not { } value) return;
            var comment = string.IsNullOrWhiteSpace(FeedbackComment) ? null : FeedbackComment.Trim();
            if (_feedbackEventId != value.Id || _feedbackAttempt is null ||
                _feedbackAttempt.ExpectedVersion != value.Version ||
                _feedbackAttempt.FalsePositive != FalsePositive || _feedbackAttempt.Comment != comment)
            {
                _feedbackEventId = value.Id;
                _feedbackAttempt =
                    new AutoModFalsePositiveRequest(Guid.NewGuid(), value.Version, FalsePositive, comment);
            }

            var sourceAccessVersion = _journal.SourceAccessVersion;
            var savedEvent = await ExecuteAsync((api, address, token, ct) => api.SetAutoModFalsePositiveAsync(address,
                token,
                value.Id, _feedbackAttempt, ct));
            if (!CanReadJournal) return;
            SelectedEvent = sourceAccessVersion == _journal.SourceAccessVersion ? savedEvent : AutoModJournalState.HideSource(savedEvent);
            _feedbackAttempt = null;
            var index = Events.Select((item, position) => (item, position))
                .FirstOrDefault(item => item.item.Id == value.Id);
            if (index.item is not null) Events[index.position] = SelectedEvent;
            NotifyLists();
            NotifyFeedbackChanged();
            Status = TextValue.Resource("UiChangesSaved");
        }, AutoModOperation.Journal);
    }

    private bool CanPickExportDestination() => CanExport && _exportDestinationPicker is not null;

    [RelayCommand(CanExecute = nameof(CanPickExportDestination))]
    private async Task ExportAsync()
    {
        if (!CanExport || _disposed || _exportDestinationPicker is not { } picker) return;
        try
        {
            await picker(_lifetime.Token, (path, pickerToken) =>
                !_disposed && !pickerToken.IsCancellationRequested && CanExport &&
                ReferenceEquals(_exportDestinationPicker, picker)
                    ? ExportFileAsync(path, pickerToken)
                    : Task.CompletedTask);
        }
        catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested ||
                                                       _lifetime.IsCancellationRequested || _disposed ||
                                                       !ReferenceEquals(_exportDestinationPicker, picker))
        {
        }
        catch (Exception)
        {
            if (!_disposed && ReferenceEquals(_exportDestinationPicker, picker)) ShowExportFailure();
        }
    }

    internal void SetExportDestinationPicker(
        Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task>, Task>? picker)
    {
        if (ReferenceEquals(_exportDestinationPicker, picker)) return;
        _exportDestinationPicker = picker;
        ExportCommand.NotifyCanExecuteChanged();
    }

    internal void ClearExportDestinationPicker(Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task>, Task> picker)
    {
        if (ReferenceEquals(_exportDestinationPicker, picker)) SetExportDestinationPicker(null);
    }

    private void ShowExportFailure()
    {
        SetFeedback(TextValue.Resource("AutoModExportFailed"), true);
    }

    private Task<bool> ExportFileAsync(PickedLocalFile destination, CancellationToken cancellationToken = default)
    {
        return RunExportAsync(token => AtomicJournalExport.SaveAsync(destination.Path, WriteJournalAsync, token,
            destination.OverwriteConfirmed), cancellationToken);
    }

    private async Task<bool> RunExportAsync(Func<CancellationToken, Task<bool>> write,
        CancellationToken cancellationToken)
    {
        if (!CanExport) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _exportCancellation = linked;
        var written = false;
        try
        {
            var completed =
                await RunOperationAsync(async () => written = await write(linked.Token), AutoModOperation.Export);
            if (completed && written) SetFeedback(TextValue.Resource("AutoModExported"), false);
            return completed && written;
        }
        finally
        {
            if (ReferenceEquals(_exportCancellation, linked)) _exportCancellation = null;
        }
    }

    private async Task<bool> WriteJournalAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (!CanReadJournal) throw new OperationCanceledException(cancellationToken);
        var query = (_journal.AppliedQuery ?? BuildQuery()) with { Cursor = null, Limit = 100 };
        return await AutoModJournalWriter.WriteAsync(stream, query,
            (page, ct) => ExecuteAsync((api, address, token, innerCt) =>
                api.GetAutoModEventsAsync(address, token, page, true, innerCt), ct),
            () => CanReadJournal, cancellationToken);
    }

    private bool ValidateDraft(bool preview = false)
    {
        if (Editor?.Validate(CanSetTimeout || preview) == true) return true;

        SetFeedback(TextValue.Resource("AutoModValidationSummary"), true);
        ReportValidationFailure(Editor?.FirstInvalidField);
        return false;
    }

    private AutoModEventQuery BuildQuery(string? cursor = null)
    {
        var from = FilterFrom?.Date;
        var to = FilterTo?.Date;
        if (from is null || to is null || from <= to)
            return new AutoModEventQuery(cursor, UserId: FilterMember?.Id ?? ParseOptional(FilterUserId),
                RuleId: FilterRule?.Id ?? ParseOptional(FilterRuleId),
                Trigger: FilterType?.Value, Action: FilterAction?.Value,
                From: from, To: to?.AddDays(1).AddTicks(-1));

        FilterError = TextValue.Resource("AutoModDateRangeInvalid");
        throw new ArgumentException("Invalid date range.");

        Guid? ParseOptional(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null :
                Guid.TryParse(value.Trim(), out var id) && id != Guid.Empty ? id :
                throw new ArgumentException("Invalid filter identifier.");
        }
    }

    private async Task ReloadRulesAsync()
    {
        var result = await ExecuteAsync((api, address, token, ct) => api.GetAutoModRulesAsync(address, token, ct));
        if (!CanManage) return;
        Rules.Clear();
        foreach (var item in result.Rules.OrderBy(value => value.Trigger).ThenBy(value => value.Name, StringComparer.CurrentCulture)) Rules.Add(item);
        OnPropertyChanged(nameof(HasRules));
        NotifyLists();
        NotifyOperationState();
    }

    private async Task LoadEventsCoreAsync(bool append)
    {
        if (!CanReadJournal || (append && _journal.NextCursor is null)) return;
        var sourceAccessVersion = _journal.SourceAccessVersion;
        var query = _journal.CreateQuery(append, () => BuildQuery());
        AutoModEventPageDto page;
        try
        {
            page = await ExecuteAsync((api, address, token, ct) => api.GetAutoModEventsAsync(address, token,
                query, cancellationToken: ct));
        }
        catch
        {
            _journal.MarkReadFailed();
            OnPropertyChanged(nameof(ShowJournalEmptyState));
            throw;
        }

        if (!CanReadJournal) return;
        _journal.ApplyPage(query, page, append, sourceAccessVersion);
        OnPropertyChanged(nameof(HasMoreEvents));
        OnPropertyChanged(nameof(HasEvents));
        OnPropertyChanged(nameof(ShowJournalEmptyState));
        NotifyLists();
        NotifyFilterChanged();
    }

    private void SetEditor(AutoModRuleDto? value, AutoModTrigger trigger = AutoModTrigger.CustomKeywords)
    {
        if (Editor is not null) Editor.Changed -= OnDraftChanged;
        Editor = new AutoModRuleEditor(trigger, _roles, _channels, value);
        Editor.Changed += OnDraftChanged;
        ShowDeleteConfirmation = false;
        TestResult = string.Empty;
        OnPropertyChanged(nameof(HasDraftChanges));
        OnPropertyChanged(nameof(HasRuleDraftChanges));
        NotifyOperationState();
    }

    private void ClearEditor()
    {
        if (Editor is not null) Editor.Changed -= OnDraftChanged;
        Editor = null;
        RuleEditorOpen = false;
        ShowDeleteConfirmation = false;
        NotifyOperationState();
    }

    /// <summary>Discards only local moderation drafts after the surrounding workspace confirms leaving without saving.</summary>
    public void DiscardDrafts()
    {
        if (Editor?.Id is { } id && Rules.FirstOrDefault(value => value.Id == id) is { } saved) SetEditor(saved);
        else ClearEditor();
        ResetFeedback();
        ShowDiscardConfirmation = ShowDeleteConfirmation = false;
        _pendingDraftAction = null;
    }

    [RelayCommand]
    private void ResetFeedback()
    {
        CancelFeedbackDiscard();
        FalsePositive = SelectedEvent?.FalsePositive ?? false;
        FeedbackComment = SelectedEvent?.Comment ?? string.Empty;
    }

    private void RequestDraftChange(Action action)
    {
        if (!CanSelectRule) return;
        if (Editor?.IsDirty == true)
        {
            _pendingDraftAction = action;
            ShowDiscardConfirmation = true;
        }
        else
        {
            action();
        }
    }

    private void OnDraftChanged(object? sender, EventArgs e)
    {
        InvalidatePreview();
        ShowDeleteConfirmation = false;
        OnPropertyChanged(nameof(HasDraftChanges));
        OnPropertyChanged(nameof(HasRuleDraftChanges));
        NotifyOperationState();
    }

    partial void OnEditorChanged(AutoModRuleEditor? value)
    {
        if (value is null) RuleEditorOpen = false;
        OnPropertyChanged(nameof(HasEditor));
        OnPropertyChanged(nameof(HasNewRule));
        OnPropertyChanged(nameof(ShowRuleEditor));
        OnPropertyChanged(nameof(ShowRuleFooter));
        OnPropertyChanged(nameof(HasRuleDraftChanges));
        OnPropertyChanged(nameof(HasDraftChanges));
        OnPropertyChanged(nameof(DeleteRuleName));
        OnPropertyChanged(nameof(RuleRows));
    }

    private void OnSelectedEventChanged()
    {
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(ShowJournalDetails));
        OnPropertyChanged(nameof(EventRows));
        OnPropertyChanged(nameof(SelectedEventHeading));
        OnPropertyChanged(nameof(SelectedEventActions));
        OnPropertyChanged(nameof(SelectedEventMatches));
        NotifyFeedbackChanged();
    }

    private Task<T> ExecuteAsync<T>(Func<IAutoModerationApi, Uri, string, CancellationToken, Task<T>> action,
        CancellationToken? cancellationToken = null)
    {
        return _client.ExecuteAsync((api, address, token, ct) => action((IAutoModerationApi)api, address, token, ct),
            cancellationToken ?? _lifetime.Token);
    }

    private Task<bool> RunAsync(Func<Task> action, AutoModOperation operation = AutoModOperation.Rule,
        bool clearFeedback = true)
    {
        return RunOperationAsync(action, operation, clearFeedback);
    }

    public void RefreshAccess()
    {
        if (!CanManage)
        {
            Rules.Clear();
            if (Editor is not null) Editor.Changed -= OnDraftChanged;
            Editor = null;
            _roles.Clear();
            _channels.Clear();
        }

        if (!CanReadJournal)
        {
            _journal.ClearVisibleEvents();
            SelectedEvent = null;
            FalsePositive = false;
            FeedbackComment = string.Empty;
            _exportCancellation?.Cancel();
        }

        foreach (var property in new[]
                 {
                     nameof(CanManage), nameof(CanReadJournal), nameof(CanSetTimeout),
                     nameof(CanEdit), nameof(CanRead), nameof(CanChangeEnabled), nameof(SettingsStatus),
                      nameof(HasRules), nameof(HasEvents), nameof(ShowJournalEmptyState)
                 }) OnPropertyChanged(property);
        NotifyLists();
    }

    private void OnAccessChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshAccess);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetExportDestinationPicker(null);
        _client.StateChanged -= OnAccessChanged;
        _exportCancellation?.Cancel();
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (Editor is not null) Editor.Changed -= OnDraftChanged;
    }
}

public sealed record AutoModActionOption(AutoModActionKind Value, TextValue Name);
