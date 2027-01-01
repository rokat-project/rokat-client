using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Saves the permission-filtered streamed journal through the platform's ordinary file picker.</summary>
public sealed partial class AutoModerationView : UserControl
{
    private AutoModerationViewModel? _model;
    private CancellationTokenSource? _attachment;
    private bool _pickerOpen;
    private Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task>, Task>? _pickExportDestination;
    private Guid? _ruleReturnId;
    private int _ruleReturnIndex = -1;
    private double _ruleListOffset;
    private Guid? _journalReturnId;
    private int _journalReturnIndex = -1;
    private double _journalListOffset;
    private long _focusRevision;

    public AutoModerationView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AutoModerationViewModel>(ObserveModel);
    }

    private void ObserveModel(AutoModerationViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        DetachModel();
        if (model is null) return;
        _model = model;
        var attachment = _attachment = new CancellationTokenSource();
        _pickExportDestination = (token, consume) => PickExportDestinationAsync(attachment, consume, token);
        model.SetExportDestinationPicker(_pickExportDestination);
        model.ValidationFailed += OnValidationFailed;
        model.PropertyChanged += OnModelPropertyChanged;
    }

    private void DetachModel()
    {
        var attachment = _attachment;
        _attachment = null;
        if (_model is { } model)
        {
            model.ValidationFailed -= OnValidationFailed;
            model.PropertyChanged -= OnModelPropertyChanged;
            if (_pickExportDestination is { } picker) model.ClearExportDestinationPicker(picker);
        }

        _model = null;
        _pickExportDestination = null;
        _ruleReturnId = _journalReturnId = null;
        _ruleReturnIndex = _journalReturnIndex = -1;
        _ruleListOffset = _journalListOffset = 0;
        _focusRevision++;
        attachment?.Cancel();
        attachment?.Dispose();
    }

    private void OnRuleRowGotFocus(object? sender, FocusChangedEventArgs args) => CaptureRuleRow(sender);

    private void OnRuleRowPointerPressed(object? sender, PointerPressedEventArgs args) => CaptureRuleRow(sender);

    private void CaptureRuleRow(object? sender)
    {
        if (sender is not Control { DataContext: AutoModRuleRow row }) return;
        _ruleReturnId = row.Rule.Id;
        _ruleReturnIndex = RuleRowsControl.Items.IndexOf(row);
        _ruleListOffset = RuleWorkspaceScroll.Offset.Y;
    }

    private void OnJournalRowGotFocus(object? sender, FocusChangedEventArgs args) => CaptureJournalRow(sender);

    private void OnJournalRowPointerPressed(object? sender, PointerPressedEventArgs args) => CaptureJournalRow(sender);

    private void CaptureJournalRow(object? sender)
    {
        if (sender is not Control { DataContext: AutoModEventRow row }) return;
        _journalReturnId = row.Event.Id;
        _journalReturnIndex = JournalEventsControl.Items.IndexOf(row);
        _journalListOffset = JournalWorkspaceScroll.Offset.Y;
    }

    private void OnRuleListScrollChanged(object? sender, ScrollChangedEventArgs args)
    {
        if (_model is { ShowRuleList: true, JournalPane: false }) _ruleListOffset = RuleWorkspaceScroll.Offset.Y;
    }

    private void OnJournalListScrollChanged(object? sender, ScrollChangedEventArgs args)
    {
        if (_model is { ShowJournalList: true, JournalPane: true })
            _journalListOffset = JournalWorkspaceScroll.Offset.Y;
    }

    private void OnValidationFailed(AutoModValidationField field)
    {
        FocusField(field switch
        {
            AutoModValidationField.RuleName => RuleNameInput,
            AutoModValidationField.Keywords => WordsInput,
            AutoModValidationField.Patterns => PatternsInput,
            AutoModValidationField.AllowedWords => AllowedWordsInput,
            AutoModValidationField.SpamConditions => SpamConditions,
            AutoModValidationField.MentionLimit => MentionLimitInput,
            AutoModValidationField.Actions => BlockActionInput,
            AutoModValidationField.AlertChannel => AlertChannelInput,
            AutoModValidationField.Timeout => TimeoutActionInput,
            AutoModValidationField.Explanation => ExplanationInput,
            AutoModValidationField.Exemptions => EditorSectionHeading,
            AutoModValidationField.TestContent => TestContentInput,
            _ => null
        });
    }

    private void FocusField(Control? input)
    {
        if (input is null || _attachment is not { } attachment) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_attachment, attachment) || !input.IsEffectivelyVisible) return;
            input.BringIntoView();
            input.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not AutoModerationViewModel model || !ReferenceEquals(model, _model)) return;
        switch (args.PropertyName)
        {
            case nameof(AutoModerationViewModel.ShowRuleList) when model is { ShowRuleList: true, JournalPane: false }:
                RestoreRuleListFocus(model);
                return;
            case nameof(AutoModerationViewModel.ShowJournalList) when model is { ShowJournalList: true, JournalPane: true }:
                RestoreJournalListFocus(model);
                return;
            case nameof(AutoModerationViewModel.RuleEditorOpen) when model.ShowRuleEditor:
                FocusRuleEditor(model);
                return;
        }

        FocusField(args.PropertyName switch
        {
            nameof(AutoModerationViewModel.ShowDiscardConfirmation) when model.ShowDiscardConfirmation =>
                KeepRuleDraftInput,
            nameof(AutoModerationViewModel.ShowDeleteConfirmation) when model.ShowDeleteConfirmation =>
                KeepRuleDeleteInput,
            nameof(AutoModerationViewModel.ShowFeedbackDiscardConfirmation) when model.ShowFeedbackDiscardConfirmation
                => KeepFeedbackDraftInput,
            nameof(AutoModerationViewModel.ShowJournalDetails) when model is { ShowJournalDetails: true, JournalPane: true } =>
                EventDetailsPanel,
            nameof(AutoModerationViewModel.JournalFiltersOpen) when model.JournalFiltersOpen =>
                JournalFiltersHeading,
            nameof(AutoModerationViewModel.ChoosingRuleType) when model.ChoosingRuleType => TypePickerHeading,
            nameof(AutoModerationViewModel.EditorSection) => EditorSectionHeading,
            _ => null
        });
    }

    private void RestoreRuleListFocus(AutoModerationViewModel model)
    {
        var attachment = _attachment;
        var revision = ++_focusRevision;
        var ruleId = _ruleReturnId;
        var index = _ruleReturnIndex;
        var offset = _ruleListOffset;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_attachment, attachment) || revision != _focusRevision || !model.ShowRuleList ||
                model.JournalPane) return;
            RuleWorkspaceScroll.Offset = new Vector(RuleWorkspaceScroll.Offset.X, offset);
            Control? target = FindReturnRow(RuleRowsControl, ruleId, index, static (AutoModRuleRow row) => row.Rule.Id);
            target ??= RuleListHeading;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void RestoreJournalListFocus(AutoModerationViewModel model)
    {
        var attachment = _attachment;
        var revision = ++_focusRevision;
        var eventId = _journalReturnId;
        var index = _journalReturnIndex;
        var offset = _journalListOffset;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_attachment, attachment) || revision != _focusRevision || !model.ShowJournalList ||
                !model.JournalPane) return;
            JournalWorkspaceScroll.Offset = new Vector(JournalWorkspaceScroll.Offset.X, offset);
            Control? target = FindReturnRow(JournalEventsControl, eventId, index,
                static (AutoModEventRow row) => row.Event.Id);
            target ??= JournalListHeading;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static Button? FindReturnRow<T>(ItemsControl list, Guid? id, int index, Func<T, Guid> getId)
    {
        if (id is null) return null;
        var rows = list.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("adminWorkspaceRow") &&
                             button is { DataContext: T, IsEffectivelyEnabled: true, IsEffectivelyVisible: true })
            .ToArray();
        var target = rows.FirstOrDefault(button => button.DataContext is T item && getId(item) == id);
        return target ?? (index >= 0 && rows.Length > 0 ? rows[Math.Min(index, rows.Length - 1)] : null);
    }

    private void FocusRuleEditor(AutoModerationViewModel model)
    {
        var attachment = _attachment;
        var revision = ++_focusRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_attachment, attachment) || revision != _focusRevision || !model.ShowRuleEditor ||
                model.JournalPane) return;
            RuleWorkspaceScroll.Offset = default;
            RuleNameInput.BringIntoView();
            RuleNameInput.Focus();
        }, DispatcherPriority.Loaded);
    }

    private async Task PickExportDestinationAsync(CancellationTokenSource attachment, Func<PickedLocalFile, CancellationToken, Task> consume,
        CancellationToken cancellationToken)
    {
        if (_pickerOpen || !ReferenceEquals(_attachment, attachment) ||
            TopLevel.GetTopLevel(this) is not { } storage) return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attachment.Token);
        cancellationToken = linked.Token;
        _pickerOpen = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = await storage.SaveFilePickerFromLocalFolderAsync(new FilePickerSaveOptions
            {
                Title = Localization.Strings.Get("AutoModExport"),
                SuggestedFileName = "rokat-moderation.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            }, cancellationToken);
            if (file is null) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_attachment, attachment))
                throw new OperationCanceledException(cancellationToken);
            await consume(file, cancellationToken);
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The export request was canceled.", error, cancellationToken);
        }
        finally
        {
            _pickerOpen = false;
        }
    }
}
