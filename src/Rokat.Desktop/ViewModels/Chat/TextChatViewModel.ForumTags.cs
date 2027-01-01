using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Keeps topic tag drafts separate from forum presets and applies one tag to the server-paged list.</summary>
public sealed partial class TextChatViewModel
{
    private IReadOnlyList<string> _forumFilterTags = [];
    private Guid? _forumTagScope;

    public ObservableCollection<string> ForumDraftTags { get; } = [];
    public ObservableCollection<string> ForumPostEditTags { get; } = [];
    public ObservableCollection<string> ForumAvailableTagChoices { get; } = [];
    public ObservableCollection<ForumTagFilterOption> ForumTagFilters { get; } = [];
    public bool HasForumDraftTags => ForumDraftTags.Count > 0;
    public bool HasForumAvailableTagChoices => ForumAvailableTagChoices.Count > 0;
    public bool HasForumTagFilters => ForumTagFilters.Count > 1;
    public bool HasForumTagFilter => !string.IsNullOrWhiteSpace(ForumTagFilter);
    public bool HasForumTagError => !TextValue.IsEmpty(ForumTagError);
    public bool HasForumPostTagError => !TextValue.IsEmpty(ForumPostTagError);

    [ObservableProperty] public partial string ForumCustomTagDraft { get; set; } = string.Empty;
    [ObservableProperty] public partial string ForumPostCustomTagDraft { get; set; } = string.Empty;
    [ObservableProperty] public partial string ForumAvailableTagsDraft { get; set; } = string.Empty;
    [ObservableProperty] public partial string ForumTagFilter { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForumTagError))]
    public partial TextValue ForumTagError { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForumPostTagError))]
    public partial TextValue ForumPostTagError { get; private set; } = string.Empty;

    private void InitializeForumTags()
    {
        ForumDraftTags.CollectionChanged += (_, _) =>
        {
            SaveForumDraft();
            OnPropertyChanged(nameof(HasForumDraftTags));
        };
    }

    [RelayCommand]
    private void AddForumTag(string? value)
    {
        if (!CanCreateForumPost) return;
        if (ForumTagDraftPolicy.TryAdd(ForumDraftTags, value ?? ForumCustomTagDraft, out var error) && value is null)
            ForumCustomTagDraft = string.Empty;
        ForumTagError = error;
    }

    [RelayCommand]
    private void RemoveForumTag(string? value)
    {
        if (!CanCreateForumPost || value is null) return;
        ForumDraftTags.Remove(value);
        ForumTagError = string.Empty;
    }

    [RelayCommand]
    private void AddForumPostTag(string? value)
    {
        if (!CanEditForumPostForm) return;
        if (ForumTagDraftPolicy.TryAdd(ForumPostEditTags, value ?? ForumPostCustomTagDraft, out var error) && value is null)
            ForumPostCustomTagDraft = string.Empty;
        ForumPostTagError = error;
    }

    [RelayCommand]
    private void RemoveForumPostTag(string? value)
    {
        if (!CanEditForumPostForm || value is null) return;
        ForumPostEditTags.Remove(value);
        ForumPostTagError = string.Empty;
    }

    [RelayCommand]
    private async Task SelectForumTagAsync(string? value)
    {
        ForumTagFilter = value ?? string.Empty;
        if (IsForumTopic) await BackToForumAsync();
    }

    private void OnForumTagFilterChanged()
    {
        OnPropertyChanged(nameof(HasForumTagFilter));
        OnPropertyChanged(nameof(ForumEmptyTitle));
        OnPropertyChanged(nameof(HasForumFilter));
        RefreshForumTagFilters();
        if (!_applyingForumDefaults && _forumSelection.HasValue && IsForumList) _ = ReloadForumAsync();
    }

    private void OnForumCustomTagDraftChanged()
    {
        ForumTagError = string.Empty;
        SaveForumDraft();
    }

    private void RestoreForumTagDraft(IReadOnlyList<string>? tags, string? customTag)
    {
        ForumDraftTags.Clear();
        foreach (var tag in tags ?? []) ForumDraftTags.Add(tag);
        ForumCustomTagDraft = customTag ?? string.Empty;
        ForumTagError = string.Empty;
    }

    private void RestoreForumPostTags(ForumPostDto post)
    {
        ForumPostEditTags.Clear();
        foreach (var tag in post.Tags ?? []) ForumPostEditTags.Add(tag);
        ForumPostCustomTagDraft = string.Empty;
        ForumPostTagError = string.Empty;
    }

    private void ApplyForumAvailableTags(ForumSettingsDto settings, bool restoreSettingsDraft)
    {
        ForumAvailableTagChoices.Clear();
        foreach (var tag in settings.AvailableTags ?? []) ForumAvailableTagChoices.Add(tag);
        OnPropertyChanged(nameof(HasForumAvailableTagChoices));
        if (restoreSettingsDraft)
            ForumAvailableTagsDraft = string.Join(Environment.NewLine, settings.AvailableTags ?? []);
    }

    private void ApplyForumFilterTags(ForumPostPage page)
    {
        _forumFilterTags = (string[])[.. ForumAvailableTagChoices.Concat(page.AvailableTags ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        RefreshForumTagFilters();
    }

    private void RefreshForumTagFilters()
    {
        ForumTagFilters.Clear();
        foreach (var option in ForumTagDraftPolicy.FilterOptions(_forumFilterTags, ForumTagFilter))
            ForumTagFilters.Add(option);
        OnPropertyChanged(nameof(HasForumTagFilters));
    }

    private void SetForumTagScope(Guid? forumId)
    {
        if (forumId.HasValue && _forumTagScope == forumId) return;
        _forumTagScope = forumId;
        _forumFilterTags = [];
        ForumAvailableTagsDraft = string.Empty;
        ForumAvailableTagChoices.Clear();
        if (forumId is null) ForumTagFilters.Clear();
        OnPropertyChanged(nameof(HasForumAvailableTagChoices));
        _applyingForumDefaults = true;
        try
        {
            ForumTagFilter = string.Empty;
        }
        finally
        {
            _applyingForumDefaults = false;
        }

        if (forumId.HasValue)
        {
            RefreshForumTagFilters();
            return;
        }

        // Resetting the selected tag can rebuild the list through OnForumTagFilterChanged.
        ForumTagFilters.Clear();
        OnPropertyChanged(nameof(HasForumTagFilters));
    }

    private bool TryReadForumAvailableTags(out string[] tags)
    {
        if (ForumTagDraftPolicy.TryReadAvailable(ForumAvailableTagsDraft, out tags)) return true;
        ErrorText = TextValue.Resource("ForumAvailableTagsInvalid");
        return false;
    }

    private static bool TryReadForumTopicTags(IEnumerable<string> selected, string pending,
        out string[] tags, out TextValue error) =>
        ForumTagDraftPolicy.TryReadTopic(selected, pending, out tags, out error);
}
