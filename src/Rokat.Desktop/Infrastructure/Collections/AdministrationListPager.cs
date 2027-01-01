using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Collections;

/// <summary>Bounds long administrative lists and keeps the current page valid as live data changes.</summary>
public sealed partial class AdministrationListPager(int pageSize = 6) : ObservableObject
{
    private int _pageSize = Math.Max(1, pageSize);
    public int PageSize => _pageSize;
    public void SetPageSize(int size)
    {
        size = Math.Max(1, size);
        if (size == _pageSize) return;
        var firstItem = Offset;
        _pageSize = size;
        OnPropertyChanged(nameof(PageSize));
        Page = Math.Min(firstItem / size, PageCount - 1);
        NotifyState();
    }
    [ObservableProperty] public partial int Count { get; private set; }
    [ObservableProperty] public partial int Page { get; private set; }
    public int Offset => Page * PageSize;
    public int PageCount => Math.Max(1, (Count + PageSize - 1) / PageSize);
    public bool IsVisible => Count > PageSize;
    public bool CanPrevious => Page > 0;
    public bool CanNext => Page + 1 < PageCount;
    public TextValue Summary => TextValue.Resource("AdminListPage", Page + 1, PageCount, Count);

    public void Update(int count, bool reset = false)
    {
        Count = count;
        Page = reset ? 0 : Math.Min(Page, PageCount - 1);
        NotifyState();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Page)) NotifyState();
        base.OnPropertyChanged(e);
    }

    private void NotifyState()
    {
        foreach (var name in new[]
                 {
                     nameof(Offset), nameof(PageCount), nameof(IsVisible), nameof(CanPrevious), nameof(CanNext),
                     nameof(Summary)
                 })
            OnPropertyChanged(name);
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPrevious))]
    private void Previous()
    {
        Page--;
    }

    [RelayCommand(CanExecute = nameof(CanNext))]
    private void Next()
    {
        Page++;
    }
}
