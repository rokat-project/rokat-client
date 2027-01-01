using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Loads and presents the server's paginated participant directory and authorized join-source details.</summary>
public sealed partial class AdministrationParticipantsViewModel(
    AdministrationClient client, Func<ProfileSession?> getProfile,
    CancellationToken lifetime)
    : ObservableObject, IDisposable
{
    private const int PageSize = 20;
    private const string AvatarScope = "adminParticipants";
    private CancellationTokenSource? _request;
    private int _revision;
    private bool _visible;
    private bool _disposed;
    private int _page = 1;
    private int _totalCount;
    private bool _canViewJoinSource;
    private bool _hadSourcePermission = client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);
    private bool _hadRolePermission = client.CanManageRoles;

    public bool ShowRoleColumn => CanOpen && client.CanManageRoles && Items.Any(item => item.Role is not null);

    public ObservableCollection<AdministrationParticipantItem> Items { get; } = [];

    internal bool ContainsVisibleParticipant(AdministrationParticipantItem item) =>
        !_disposed && _visible && CanOpen && Items.Contains(item);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowError))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowError), nameof(HasSearch))]
    public partial TextValue Error { get; private set; } = TextValue.Raw(string.Empty);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearch))]
    public partial string SearchText { get; set; } = string.Empty;

    public bool CanViewJoinSource => _canViewJoinSource && CanOpen &&
        client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);

    public bool ShowEmptyState => HasLoaded && !IsBusy && !ShowError && Items.Count == 0;
    public bool ShowError => !HasResults && !TextValue.IsEmpty(Error);
    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchText);
    public bool HasPreviousPage => _page > 1 && !IsBusy;
    public bool HasNextPage => _page < Math.Max(1, (int)Math.Ceiling(_totalCount / (double)PageSize)) && !IsBusy;
    public bool HasPager => _totalCount > PageSize;
    public int TotalCount => _totalCount;
    public TextValue PageSummary => TextValue.Resource("AdminParticipantsPage", _page,
        Math.Max(1, (int)Math.Ceiling(_totalCount / (double)PageSize)));
    public bool HasResults => Items.Count > 0;
    public bool HasLoaded { get; private set; }
    private bool CanOpen => client.CanOpenPanel && client.CanOpenSection("adminParticipants");

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearch));
        if (!_visible || _disposed || !CanOpen) return;
        _page = 1;
        _ = LoadPageAsync(1, value, debounce: true);
    }

    public void SetVisible(bool value, bool preservePage = false)
    {
        if (_visible == value) return;
        _visible = value;
        if (!value) ClearData(preservePage);
    }

    public void RefreshAccess()
    {
        var gainedRoles = !_hadRolePermission && client.CanManageRoles;
        _hadRolePermission = client.CanManageRoles;
        if (!CanOpen) ClearData();
        else
        {
            var canReadSource = client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);
            if (canReadSource != _hadSourcePermission)
            {
                _hadSourcePermission = canReadSource;
                ClearData();
                if (_visible) _ = LoadAsync();
            }
            else if (gainedRoles && _visible && (HasLoaded || IsBusy))
            {
                _ = LoadAsync();
            }
        }
        if (!client.CanManageRoles)
            foreach (var item in Items) item.Role = null;
        OnPropertyChanged(nameof(ShowRoleColumn));
        OnPropertyChanged(nameof(CanViewJoinSource));
        OnPropertyChanged(nameof(HasPreviousPage));
        OnPropertyChanged(nameof(HasNextPage));
    }

    public Task LoadAsync() => LoadPageAsync(_page, SearchText, debounce: false);

    private int _failedPage;

    [RelayCommand]
    private Task RetryAsync() => IsBusy || TextValue.IsEmpty(Error)
        ? Task.CompletedTask
        : LoadPageAsync(_failedPage, SearchText, debounce: false);

    [RelayCommand]
    private Task PreviousPage() => HasPreviousPage ? LoadPageAsync(_page - 1, SearchText, false) : Task.CompletedTask;

    [RelayCommand]
    private Task NextPage() => HasNextPage ? LoadPageAsync(_page + 1, SearchText, false) : Task.CompletedTask;

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    private async Task LoadPageAsync(int page, string? search, bool debounce)
    {
        if (!_visible || _disposed || !CanOpen) return;
        var revision = CancelCurrentRequest();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _request = request;
        SetBusy(true);
        Error = TextValue.Raw(string.Empty);
        try
        {
            if (debounce) await Task.Delay(TimeSpan.FromMilliseconds(300), request.Token);
            if (IsCurrent(revision, request.Token)) await LoadPageCoreAsync(page, search, revision, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!IsCurrent(revision, request.Token)) return;
            _failedPage = page;
            Error = TextValue.Resource("AdminParticipantsLoadFailed");
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            if (revision == _revision) SetBusy(false);
        }
    }

    private async Task LoadPageCoreAsync(int page, string? search, int revision, CancellationToken token)
    {
        var result = await client.ExecuteAsync((api, address, accessToken, ct) =>
            api.GetAdminParticipantsAsync(address, accessToken, page, NormalizeSearch(search), ct), token);
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(revision, token) || !CanOpen) return;

        var profile = getProfile();
        profile?.ReplaceScope(AvatarScope, result.Items.Select(item => new AvatarReference(
            item.UserId, item.AvatarVersion, item.HasAvatar, item.AvatarCrop)));
        var canViewSource = result.CanViewJoinSource && CanOpen &&
                            client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);
        _canViewJoinSource = canViewSource;
        Items.Clear();
        foreach (var item in result.Items)
            Items.Add(new AdministrationParticipantItem(item,
                profile?.GetAvatar(item.UserId) ?? new AvatarImageItem(), canViewSource)
            {
                Role = client.CanManageRoles ? item.HighestRole : null
            });

        _page = Math.Max(1, result.Page);
        _totalCount = Math.Max(0, result.TotalCount);
        HasLoaded = true;
        RefreshPresentation();
    }

    private static string? NormalizeSearch(string? search)
    {
        var value = search?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private int CancelCurrentRequest()
    {
        _revision++;
        _request?.Cancel();
        return _revision;
    }

    private bool IsCurrent(int revision, CancellationToken token) =>
        !_disposed && _visible && !token.IsCancellationRequested && revision == _revision;

    private void ClearData(bool preservePage = false)
    {
        CancelCurrentRequest();
        getProfile()?.ClearScope(AvatarScope);
        Items.Clear();
        if (!preservePage) _page = 1;
        _totalCount = 0;
        HasLoaded = false;
        _canViewJoinSource = false;
        _hadSourcePermission = client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);
        Error = TextValue.Raw(string.Empty);
        SetBusy(false);
        RefreshPresentation();
    }

    private void SetBusy(bool value)
    {
        IsBusy = value;
        OnPropertyChanged(nameof(HasPreviousPage));
        OnPropertyChanged(nameof(HasNextPage));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void RefreshPresentation()
    {
        foreach (var name in new[]
                 {
                     nameof(CanViewJoinSource), nameof(ShowRoleColumn), nameof(ShowEmptyState), nameof(HasPreviousPage),
                     nameof(HasNextPage), nameof(HasPager), nameof(TotalCount), nameof(PageSummary),
                     nameof(HasResults), nameof(HasLoaded), nameof(ShowError), nameof(HasSearch)
                 }) OnPropertyChanged(name);
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearData();
    }
}
