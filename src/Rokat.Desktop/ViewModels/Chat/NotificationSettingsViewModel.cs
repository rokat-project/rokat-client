using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Edits the notification override of the channel whose settings were opened.</summary>
public sealed partial class NotificationSettingsViewModel : ObservableObject
{
    private readonly Action<TextNotificationMode> _save;
    private bool _synchronizing;

    internal NotificationSettingsViewModel(TextValue title, TextNotificationMode mode,
        Action<TextNotificationMode> save)
    {
        Title = title;
        _save = save;
        Synchronize(mode);
    }

    public TextValue Title { get; }
    [ObservableProperty] public partial TextNotificationMode SelectedMode { get; set; }

    public bool IsAllMessagesSelected
    {
        get => SelectedMode == TextNotificationMode.AllMessages;
        set
        {
            if (value) SelectedMode = TextNotificationMode.AllMessages;
        }
    }

    public bool IsMentionsOnlySelected
    {
        get => SelectedMode == TextNotificationMode.MentionsOnly;
        set
        {
            if (value) SelectedMode = TextNotificationMode.MentionsOnly;
        }
    }

    public bool IsNothingSelected
    {
        get => SelectedMode == TextNotificationMode.Nothing;
        set
        {
            if (value) SelectedMode = TextNotificationMode.Nothing;
        }
    }

    public void Synchronize(TextNotificationMode mode)
    {
        if (SelectedMode == mode) return;
        _synchronizing = true;
        try { SelectedMode = mode; }
        finally { _synchronizing = false; }
    }

    partial void OnSelectedModeChanged(TextNotificationMode value)
    {
        OnPropertyChanged(nameof(IsAllMessagesSelected));
        OnPropertyChanged(nameof(IsMentionsOnlySelected));
        OnPropertyChanged(nameof(IsNothingSelected));
        if (!_synchronizing) _save(value);
    }
}
