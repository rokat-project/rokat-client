using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Separates the rule overview, focused editing sections and preview while retaining the current draft.</summary>
public sealed partial class AutoModerationViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRuleList), nameof(ShowRuleEditor), nameof(ShowRuleFooter))]
    public partial bool RuleEditorOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConditions), nameof(ShowActions), nameof(ShowExemptions), nameof(ShowPreview))]
    public partial int EditorSection { get; private set; }

    public bool ShowRuleList => !RuleEditorOpen && !ChoosingRuleType;
    public bool ShowRuleEditor => RuleEditorOpen && HasEditor;
    public bool ShowRuleFooter => !JournalPane && ShowRuleEditor;
    public bool ShowConditions => EditorSection == 0;
    public bool ShowActions => EditorSection == 1;
    public bool ShowExemptions => EditorSection == 2;
    public bool ShowPreview => EditorSection == 3;
    public bool HasNewRule => Editor is { Id: null };

    partial void OnRuleEditorOpenChanged(bool value)
    {
        if (value && HasEditor) EditorSection = 0;
        if (!value) OnPropertyChanged(nameof(RuleRows));
    }

    /// <summary>Edits the existing enabled field through the same draft, validation and save flow as the rule editor.</summary>
    [RelayCommand]
    private void EditRuleEnabled(AutoModRuleDto? rule)
    {
        if (rule is null || !CanSelectRule || !Rules.Contains(rule)) return;
        if (Editor is { } editor && editor.Id == rule.Id)
        {
            RuleEditorOpen = true;
            editor.Enabled = !editor.Enabled;
            return;
        }

        RequestDraftChange(() =>
        {
            if (!CanEdit || !Rules.Contains(rule)) return;
            OpenEditor(rule);
            Editor!.Enabled = !rule.Enabled;
        });
        if (ShowDiscardConfirmation) OnPropertyChanged(nameof(RuleRows));
    }

    [RelayCommand]
    private void ReturnToRules()
    {
        ChoosingRuleType = false;
        RuleEditorOpen = false;
    }

    /// <summary>Returns to the changed editor, preferring the current tab if both have a draft.</summary>
    internal void ResumeDraft()
    {
        if (HasFeedbackChanges && (JournalPane || !HasRuleDraftChanges))
        {
            ShowJournal();
            ResumeEvent();
        }
        else if (HasRuleDraftChanges)
        {
            ShowRules();
            ResumeRule();
        }
    }

    [RelayCommand]
    private void ResumeRule()
    {
        ChoosingRuleType = false;
        RuleEditorOpen = HasEditor;
    }

    [RelayCommand]
    private void ShowConditionsSection()
    {
        EditorSection = 0;
    }

    [RelayCommand]
    private void ShowActionsSection()
    {
        EditorSection = 1;
    }

    [RelayCommand]
    private void ShowExemptionsSection()
    {
        EditorSection = 2;
    }

    [RelayCommand]
    private void ShowPreviewSection()
    {
        EditorSection = 3;
    }

    private void OpenEditor(AutoModRuleDto? rule, AutoModTrigger trigger = AutoModTrigger.CustomKeywords)
    {
        SetEditor(rule, trigger);
        ChoosingRuleType = false;
        EditorSection = 0;
        RuleEditorOpen = true;
    }

    private void InvalidatePreview()
    {
        TestResult = string.Empty;
        TestError = string.Empty;
    }

    private void ReportValidationFailure(AutoModValidationField? field)
    {
        if (field is not { } invalid) return;
        EditorSection = invalid switch
        {
            AutoModValidationField.Actions or AutoModValidationField.AlertChannel or AutoModValidationField.Timeout
                or AutoModValidationField.Explanation => 1,
            AutoModValidationField.Exemptions or AutoModValidationField.AllowedWords => 2,
            AutoModValidationField.TestContent => 3,
            _ => 0
        };
        ValidationFailed?.Invoke(invalid);
    }
}
