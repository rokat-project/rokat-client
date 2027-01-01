using System.ComponentModel;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps navigation indicators in sync with page drafts.</summary>
public sealed partial class AdministrationViewModel
{
    internal IReadOnlyList<AdministrationSection> DraftSections => [.. Sections.Where(section => section.HasDraft)
        .DistinctBy(section => GetLoadSectionId(section.Id))];

    internal IReadOnlyList<ChangedSection> ChangedSections => [.. DraftSections.Select(section =>
        new ChangedSection(section.Name, () => OpenDraft(section)))];

    private void RefreshNavigationDrafts()
    {
        var changed = false;
        foreach (var section in Sections)
        {
            var hasDraft = section.IsEnabled && section.Id != "connection" && HasUnsavedChangesForSection(section.Id);
            if (section.HasDraft == hasDraft) continue;
            section.HasDraft = hasDraft;
            changed = true;
        }

        if (!changed) return;
        foreach (var page in NavigationGroups.SelectMany(group => group.Pages))
            page.DraftSection = page.Tabs.FirstOrDefault(tab => tab.Section.HasDraft)?.Section;
    }

    private void OnNestedDraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AutoModerationViewModel.JournalPane)) UpdateNavigation();
        if (sender is BotIntegrationsViewModel integrations &&
            args.PropertyName is nameof(BotIntegrationsViewModel.IsWebhookWorkspace) or
                nameof(BotIntegrationsViewModel.IsBotEditorOpen) or nameof(BotIntegrationsViewModel.IsWebhookEditorOpen))
        {
            IsWorkspaceConfirmationVisible = false;
            _webhookTab = integrations.IsWebhookWorkspace;
            UpdateNavigation();
            NotifyRuntimePage();
            RefreshSectionCommands();
        }
        if (args.PropertyName != nameof(AutoModerationViewModel.HasDraftChanges)) return;
        RefreshNavigationDrafts();
        OnPropertyChanged(nameof(HasUnsavedFormChanges));
        OnPropertyChanged(nameof(HasSectionChanges));
    }
}
