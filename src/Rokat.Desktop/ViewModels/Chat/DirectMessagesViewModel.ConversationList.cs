using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.DirectMessages;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Filters local conversations and owns the list loading, empty and retry states.</summary>
public sealed partial class DirectMessagesViewModel
{
    private DirectConversationRow[] _conversationRows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConversationFilter))]
    public partial string? ConversationFilter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversationListSelection), nameof(ShowConversationFilterEmpty), nameof(ShowConversationRows),
        nameof(ShowEmptyConversation))]
    public partial IReadOnlyList<DirectConversationRow> VisibleConversations { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConversationListError), nameof(ShowConversationListWarning),
        nameof(ShowNoConversations), nameof(ShowConversationFilterEmpty), nameof(ShowEmptyConversation), nameof(ShowConversationRows))]
    private partial bool ConversationListFailed { get; set; }

    public bool HasConversationFilter => !string.IsNullOrEmpty(ConversationFilter);
    public bool ShowConversationRows => !IsLoading && !ConversationListFailed && VisibleConversations.Count > 0;
    public bool HasStorageWarningInConversationPane => HasStorageWarning && Conversations.Count > 0;
    public bool ShowConversationListError => !IsLoading && ConversationListFailed;
    public bool ShowConversationListWarning => !IsLoading && !ConversationListFailed && HasStorageWarning && Conversations.Count == 0;
    public bool ShowNoConversations => !IsLoading && !ConversationListFailed && !HasStorageWarning &&
                                       !HasConversation && !IsDeleteConfirmationVisible && Conversations.Count == 0;
    public bool ShowConversationFilterEmpty => !IsLoading && !ConversationListFailed && Conversations.Count > 0 &&
                                               VisibleConversations.Count == 0;
    public DirectConversationRow? ConversationListSelection =>
        Selected is { } selected ? VisibleConversations.FirstOrDefault(item => item.Key == selected.Key) : null;

    partial void OnConversationsChanged(IReadOnlyList<DirectConversationOverview> value)
    {
        _conversationRows = [.. value.Select(item => new DirectConversationRow(item, DirectoryFor(item.Key)))];
        RefreshConversationFilter();
    }

    private void RefreshConversationFilter()
    {
        var query = ConversationFilter?.Trim();
        VisibleConversations = string.IsNullOrEmpty(query) ? _conversationRows : [.. _conversationRows.Where(row =>
            row.Overview.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            row.Overview.ServerName.Contains(query, StringComparison.CurrentCultureIgnoreCase))];
    }

    [RelayCommand]
    private async Task RetryConversationListAsync()
    {
        if (IsLoading || _lifetime.IsCancellationRequested) return;
        IsLoading = true;
        _service.RetryInitialLoad();
        await RefreshAsync();
    }
}
