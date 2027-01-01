using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Sorts server-paged topics by the selected table header and toggles direction on repeated clicks.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty] public partial ForumSortDirection ForumDirection { get; set; } = ForumSortDirection.Descending;

    public bool IsForumActivitySort => ForumSortIndex == (int)ForumSortOrder.LatestActivity;
    public bool IsForumRepliesSort => ForumSortIndex == (int)ForumSortOrder.ReplyCount;
    public bool IsForumViewsSort => ForumSortIndex == (int)ForumSortOrder.ViewCount;
    public bool IsForumSortAscending => ForumDirection == ForumSortDirection.Ascending;
    public string ForumSortArrow => IsForumSortAscending ? "↑" : "↓";

    public TextValue ForumSortDirectionHint => TextValue.Resource(IsForumSortAscending
        ? "ForumSortToDescending"
        : "ForumSortToAscending");

    [RelayCommand]
    private void ToggleForumSortDirection()
    {
        if (IsForumList)
            ForumDirection = IsForumSortAscending ? ForumSortDirection.Descending : ForumSortDirection.Ascending;
    }

    [RelayCommand]
    private void SortForumActivity()
    {
        SortForumBy(ForumSortOrder.LatestActivity);
    }

    [RelayCommand]
    private void SortForumReplies()
    {
        SortForumBy(ForumSortOrder.ReplyCount);
    }

    [RelayCommand]
    private void SortForumViews()
    {
        SortForumBy(ForumSortOrder.ViewCount);
    }

    private void SortForumBy(ForumSortOrder sort)
    {
        if (!IsForumList) return;
        if (ForumSortIndex == (int)sort)
            ToggleForumSortDirection();
        else ForumSortIndex = (int)sort;
    }

    private void OnForumDirectionChanged()
    {
        NotifyForumSorting();
        if (!_applyingForumDefaults && _forumSelection.HasValue && IsForumList)
        {
            RememberForumSort();
            _ = ReloadForumAsync();
        }
    }

    private void NotifyForumSorting()
    {
        foreach (var property in new[]
                 {
                     nameof(IsForumActivitySort), nameof(IsForumRepliesSort), nameof(IsForumViewsSort),
                     nameof(IsForumSortAscending), nameof(ForumSortArrow),
                     nameof(ForumSortDirectionHint)
                 }) OnPropertyChanged(property);
    }
}
