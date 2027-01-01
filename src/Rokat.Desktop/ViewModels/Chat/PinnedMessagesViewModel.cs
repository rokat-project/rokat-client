using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the pinned-message panel projection and its open and close actions.</summary>
public sealed partial class PinnedMessagesViewModel(
    Func<PinnedMessageDto, CancellationToken, Task> open,
    Func<PinnedMessageDto, Task> unpin, Func<bool> canUnpin, Action close, CancellationToken lifetimeToken)
    : ObservableObject
{
    private CancellationTokenSource? _panelToken;

    public ObservableCollection<Models.Chat.PinnedMessageItem> PinnedMessages { get; } = [];
    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }

    public TextValue Title => TextValue.Format(TextValue.Resource("PinsTitle"), PinnedMessages.Count, 10);
    public bool HasPins => PinnedMessages.Count > 0;

    public void Show(IReadOnlyList<PinnedMessageDto> pins)
    {
        _panelToken?.Cancel();
        _panelToken?.Dispose();
        _panelToken = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        SetPins(pins);
        IsOpen = true;
    }

    public void SetPins(IReadOnlyList<PinnedMessageDto> pins)
    {
        PinnedMessages.Clear();
        foreach (var pin in pins)
            PinnedMessages.Add(new Models.Chat.PinnedMessageItem(pin, open, GetNavigationToken, unpin, canUnpin));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasPins));
    }

    public void SetLoading(bool value)
    {
        IsLoading = value;
    }

    public void Hide()
    {
        _panelToken?.Cancel();
        _panelToken?.Dispose();
        _panelToken = null;
        IsOpen = false;
    }

    private CancellationToken GetNavigationToken()
    {
        return _panelToken?.Token ?? new CancellationToken(true);
    }

    public void RefreshPermissions()
    {
        foreach (var pin in PinnedMessages) pin.RefreshPermissions();
    }

    [RelayCommand]
    private void Close()
    {
        close();
    }
}
