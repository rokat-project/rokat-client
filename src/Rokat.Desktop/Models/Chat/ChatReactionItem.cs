using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Renders one reaction aggregate as a clickable chat pill or picker option.</summary>
public sealed partial class ChatReactionItem : ObservableObject
{
    private readonly Func<bool> _canExecute;
    private readonly Func<Task> _toggle;

    public ChatReactionItem(ReactionSummaryDto summary, Func<bool> canExecute, Func<Task> toggle)
        : this((summary ?? throw new ArgumentNullException(nameof(summary))).Emoji, summary.Count,
            summary.IsMine, canExecute, toggle)
    {
    }

    public ChatReactionItem(string emoji, int count, bool isMine, Func<bool> canExecute, Func<Task> toggle)
    {
        _canExecute = canExecute;
        _toggle = toggle;
        Emoji = emoji;
        Count = count;
        IsMine = isMine;
    }

    public string Emoji { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial int Count { get; private set; }

    [ObservableProperty] public partial bool IsMine { get; private set; }
    public string DisplayText => Count > 0 ? $"{Emoji} {Count}" : Emoji;

    [RelayCommand(CanExecute = nameof(CanExecuteToggle))]
    private Task ToggleAsync()
    {
        return _toggle();
    }

    private bool CanExecuteToggle()
    {
        return _canExecute();
    }

    internal void Update(ReactionSummaryDto summary)
    {
        if (summary.Emoji != Emoji)
            throw new ArgumentException("Reaction emoji cannot change in place.", nameof(summary));
        Count = summary.Count;
        IsMine = summary.IsMine;
    }

    internal void NotifyCanExecuteChanged()
    {
        ToggleCommand.NotifyCanExecuteChanged();
    }
}
