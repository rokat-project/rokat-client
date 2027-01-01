using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents one personalized poll snapshot while preserving an unsubmitted multiple-choice selection.</summary>
public sealed partial class PollCardItem : ObservableObject
{
    private PollDto _poll;
    private readonly ChatMessageItem _message;
    private readonly ViewModels.Chat.TextChatViewModel _owner;
    private bool _canSend;
    private DateTimeOffset _serverTime;
    private long _serverTimestamp;
    private ClockPresentation? _clockPresentation;
    private long? _remainingSeconds;
    private DateTimeOffset ServerNow => _serverTime + Stopwatch.GetElapsedTime(_serverTimestamp);

    public PollCardItem(PollDto poll, ChatMessageItem message, ViewModels.Chat.TextChatViewModel owner)
    {
        _poll = poll;
        _message = message;
        _owner = owner;
        Apply(poll);
    }

    public ObservableCollection<PollOptionItem> Options { get; } = [];
    public string Question => _poll.Question;
    public TextValue KindText => TextValue.Resource(_poll.IsAnonymous ? "PollAnonymous" : "PollPublic");
    public TextValue SelectionText => TextValue.Resource(_poll.AllowsMultipleAnswers ? "PollMultiple" : "PollSingle");
    public bool IsMultiple => _poll.AllowsMultipleAnswers;
    public bool CanViewResults => _poll.CanViewResults;
    public bool IsClosed => _poll.ClosedAt is not null || (_poll.ClosesAt is { } end && ServerNow >= end);

    internal bool NeedsClock => _poll.ClosedAt is null && _poll.ClosesAt is not null &&
                                _clockPresentation?.IsClosed != true;

    public bool CanSelect =>
        _canSend && !IsClosed && !IsBusy && (_poll.MyOptionIds.Count == 0 || _poll.AllowsVoteChange);

    public bool CanVote => CanSelect && HasChangedSelection();

    public bool ShowWithdraw => _canSend && !IsClosed && _poll is { AllowsVoteWithdrawal: true, MyOptionIds.Count: > 0 };
    public bool CanWithdraw => ShowWithdraw && !IsBusy;

    public bool ShowClose => !IsClosed && !_owner.IsArchivedFeatureMessage(_message.Message.ChannelId) &&
                             (_message.IsOwn || _message.Permissions.HasFlag(ChannelPermission.ManagePolls));

    public bool IsModeratorClose => !_message.IsOwn && _message.Permissions.HasFlag(ChannelPermission.ManagePolls);
    public bool CanClose => ShowClose && !IsBusy;

    public TextValue StatusText => IsClosed
        ? TextValue.Resource("PollClosed")
        : _poll.ClosesAt is { } end
            ? TextValue.Format(TextValue.Resource("PollTimeRemaining"),
                TextValue.Date(end.ToLocalTime(), "FullDateTimePattern"),
                TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((end - ServerNow).TotalSeconds)))
                    .ToString(@"d\.hh\:mm\:ss"))
            : TextValue.Resource("PollOpen");

    public TextValue ChangeRuleText =>
        TextValue.Resource(_poll.AllowsVoteChange ? "PollChangeAllowed" : "PollChangeDenied");

    public TextValue CompactStatusText => IsClosed
        ? TextValue.Resource("PollClosed")
        : _poll.ClosesAt is { } end
            ? TextValue.Format(TextValue.Resource("PollTimeLeft"),
                TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((end - ServerNow).TotalSeconds)))
                    .ToString(@"d\.hh\:mm\:ss"))
            : TextValue.Resource("PollOpen");

    public TextValue WithdrawalRuleText =>
        TextValue.Resource(_poll.AllowsVoteWithdrawal ? "PollWithdrawalAllowed" : "PollWithdrawalDenied");

    public TextValue ResultsRuleText => TextValue.Resource(_poll.ResultsVisibility switch
    {
        PollResultsVisibility.AfterVoting => "PollResultsAfterVote",
        PollResultsVisibility.AfterClosing => "PollResultsAfterClose",
        _ => "PollResultsImmediately"
    });

    public TextValue CountText => !_poll.CanViewResults
        ? TextValue.Resource("PollResultsHidden")
        : _poll.ParticipantCount is > 0
            ? TextValue.Format(TextValue.Resource("UiParticipantCount"), _poll.ParticipantCount.Value)
            : TextValue.Resource("PollNoVotes");

    public bool CanShowVoters => !_poll.IsAnonymous && CanViewResults;

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial TextValue ErrorText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool IsVotersOpen { get; private set; }
    [ObservableProperty] public partial bool IsVotersLoading { get; private set; }
    [ObservableProperty] public partial bool HasMoreVoters { get; private set; }
    [ObservableProperty] public partial bool IsCloseConfirmationOpen { get; private set; }
    public ObservableCollection<PollVoterDto> Voters { get; } = [];
    private Guid? _votersOption;
    private int _votersOffset;
    private Guid? _votersRequest;

    internal void Apply(PollDto poll)
    {
        if (Options.Count > 0 && (ReferenceEquals(_poll, poll) || poll.Version < _poll.Version)) return;
        var preserve = _poll.MyBallotVersion == poll.MyBallotVersion && Options.Count > 0;
        var selected = preserve
            ? Options.Where(item => item.IsSelected).Select(item => item.OptionId).ToHashSet()
            : poll.MyOptionIds.ToHashSet();
        _poll = poll;
        _serverTime = poll.ServerTime;
        _serverTimestamp = Stopwatch.GetTimestamp();
        _clockPresentation = null;
        var snapshots = poll.Options.OrderBy(item => item.Position).ToArray();
        for (var index = 0; index < snapshots.Length; index++)
        {
            var snapshot = snapshots[index];
            var item = Options.FirstOrDefault(option => option.OptionId == snapshot.OptionId);
            if (item is null)
            {
                Options.Insert(index,
                    new PollOptionItem(snapshot, selected.Contains(snapshot.OptionId), poll.AllowsMultipleAnswers,
                        this));
                continue;
            }

            var previousIndex = Options.IndexOf(item);
            if (previousIndex != index) Options.Move(previousIndex, index);
            item.Apply(snapshot, selected.Contains(snapshot.OptionId));
        }

        while (Options.Count > snapshots.Length) Options.RemoveAt(Options.Count - 1);
        _votersRequest = null;
        IsVotersLoading = false;
        Voters.Clear();
        IsVotersOpen = false;
        HasMoreVoters = false;
        RefreshPermissions();
        foreach (var property in new[]
                 {
                     nameof(Question), nameof(KindText), nameof(SelectionText), nameof(IsMultiple),
                     nameof(CanViewResults), nameof(CanShowVoters), nameof(CountText),
                     nameof(ChangeRuleText), nameof(WithdrawalRuleText), nameof(ResultsRuleText)
                 }) OnPropertyChanged(property);
        _owner.NotifyPollClockChanged(this);
    }

    internal void RefreshPermissions()
    {
        _canSend = _owner.CanCompose && _owner.SelectedSummary?.Id == _message.Message.ChannelId;
        RefreshClock();
    }

    internal void RefreshClock()
    {
        var current = new ClockPresentation(IsClosed, CanSelect, CanVote, ShowWithdraw, CanWithdraw,
            ShowClose, IsModeratorClose, CanClose);
        var previous = _clockPresentation;
        var seconds = current.IsClosed || _poll.ClosesAt is null
            ? (long?)null
            : (long)Math.Max(0, Math.Ceiling((_poll.ClosesAt.Value - ServerNow).TotalSeconds));
        _clockPresentation = current;
        if (previous?.IsClosed != current.IsClosed) OnPropertyChanged(nameof(IsClosed));
        if (previous?.CanSelect != current.CanSelect)
        {
            OnPropertyChanged(nameof(CanSelect));
            foreach (var option in Options) option.Refresh();
        }

        if (previous?.CanVote != current.CanVote)
        {
            OnPropertyChanged(nameof(CanVote));
            VoteCommand.NotifyCanExecuteChanged();
        }

        if (previous?.ShowWithdraw != current.ShowWithdraw) OnPropertyChanged(nameof(ShowWithdraw));
        if (previous?.CanWithdraw != current.CanWithdraw)
        {
            OnPropertyChanged(nameof(CanWithdraw));
            WithdrawCommand.NotifyCanExecuteChanged();
        }

        if (previous?.ShowClose != current.ShowClose) OnPropertyChanged(nameof(ShowClose));
        if (previous?.IsModeratorClose != current.IsModeratorClose) OnPropertyChanged(nameof(IsModeratorClose));
        if (previous?.CanClose != current.CanClose)
        {
            OnPropertyChanged(nameof(CanClose));
            CloseCommand.NotifyCanExecuteChanged();
            ConfirmCloseCommand.NotifyCanExecuteChanged();
        }

        if (previous is null || previous.Value.IsClosed != current.IsClosed || _remainingSeconds != seconds)
        {
            _remainingSeconds = seconds;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(CompactStatusText));
        }

        if (!ShowClose) IsCloseConfirmationOpen = false;
    }

    private bool HasChangedSelection()
    {
        var selected = 0;
        var changed = false;
        foreach (var option in Options)
        {
            if (!option.IsSelected) continue;
            selected++;
            if (!_poll.MyOptionIds.Contains(option.OptionId)) changed = true;
        }

        return selected > 0 && (changed || selected != _poll.MyOptionIds.Count);
    }

    private readonly record struct ClockPresentation(
        bool IsClosed,
        bool CanSelect,
        bool CanVote,
        bool ShowWithdraw,
        bool CanWithdraw,
        bool ShowClose,
        bool IsModeratorClose,
        bool CanClose);

    [RelayCommand]
    private async Task SelectOptionAsync(PollOptionItem? option)
    {
        if (!CanSelect || option is null || !Options.Contains(option)) return;
        if (IsMultiple) option.IsSelected = !option.IsSelected;
        else
            foreach (var item in Options)
                item.IsSelected = ReferenceEquals(item, option);

        RefreshClock();
        if (!IsMultiple && CanVote) await VoteAsync();
    }

    [RelayCommand(CanExecute = nameof(CanVote))]
    private Task VoteAsync()
    {
        return MutateAsync(() => _owner.VotePollAsync(_message,
            (Guid[])[.. Options.Where(item => item.IsSelected).Select(item => item.OptionId)], _poll.MyBallotVersion));
    }

    [RelayCommand(CanExecute = nameof(CanWithdraw))]
    private Task WithdrawAsync()
    {
        return MutateAsync(() => _owner.VotePollAsync(_message, [], _poll.MyBallotVersion));
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close()
    {
        IsCloseConfirmationOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private Task ConfirmCloseAsync()
    {
        IsCloseConfirmationOpen = false;
        return MutateAsync(() => _owner.ClosePollAsync(_message));
    }

    [RelayCommand]
    private void CancelClose()
    {
        IsCloseConfirmationOpen = false;
    }

    private async Task MutateAsync(Func<Task<PollDto?>> mutation)
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = string.Empty;
        RefreshClock();
        try
        {
            if (await mutation() is { } poll) Apply(poll);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ErrorText = TextValue.Resource("PollActionFailed");
            await _owner.RefreshPollAsync(_message);
        }
        finally
        {
            IsBusy = false;
            RefreshClock();
        }
    }

    [RelayCommand]
    private async Task ShowVotersAsync(PollOptionItem? option)
    {
        if (!CanShowVoters || option is null || !Options.Contains(option)) return;
        Voters.Clear();
        _votersOption = option.OptionId;
        _votersOffset = 0;
        IsVotersOpen = true;
        await LoadVotersAsync();
    }

    [RelayCommand]
    private Task MoreVotersAsync()
    {
        return HasMoreVoters ? LoadVotersAsync() : Task.CompletedTask;
    }

    [RelayCommand]
    private void HideVoters()
    {
        _votersRequest = null;
        IsVotersLoading = false;
        IsVotersOpen = false;
        Voters.Clear();
    }

    private async Task LoadVotersAsync()
    {
        if (_votersOption is not { } option || !CanShowVoters) return;
        var request = Guid.NewGuid();
        _votersRequest = request;
        IsVotersLoading = true;
        try
        {
            var page = await _owner.GetPollVotersAsync(_message, option, _votersOffset);
            if (_votersRequest != request || !IsVotersOpen || !CanShowVoters || page is null) return;
            foreach (var voter in page.Voters) Voters.Add(voter);
            HasMoreVoters = page.HasMore;
            _votersOffset = page.NextOffset ?? 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ErrorText = TextValue.Resource("PollActionFailed");
        }
        finally
        {
            if (_votersRequest == request) IsVotersLoading = false;
        }
    }
}

/// <summary>Displays a poll option using only the counts made visible by the server.</summary>
public sealed partial class PollOptionItem(PollOptionDto option, bool selected, bool multiple, PollCardItem poll)
    : ObservableObject
{
    private PollOptionDto _option = option;

    public Guid OptionId => _option.OptionId;
    public string Text => _option.Text;
    public bool IsMultiple => multiple;
    public bool IsSingle => !multiple;
    public string GroupName => $"poll:{poll.GetHashCode()}";
    public bool CanSelect => poll.CanSelect;
    public bool CanViewResults => poll.CanViewResults;
    public bool CanShowVoters => poll.CanShowVoters;
    public double Percentage => _option.Percentage ?? 0;

    public TextValue ResultText => _option is { VoteCount: { } count, Percentage: { } percentage }
        ? TextValue.Raw("{0} · {1}%", count, TextValue.Number(percentage, "0.#"))
        : string.Empty;

    public IAsyncRelayCommand<PollOptionItem?> SelectCommand => poll.SelectOptionCommand;
    public IAsyncRelayCommand<PollOptionItem?> VotersCommand => poll.ShowVotersCommand;
    [ObservableProperty] public partial bool IsSelected { get; set; } = selected;

    internal void Apply(PollOptionDto snapshot, bool isSelected)
    {
        var previous = _option;
        _option = snapshot;
        IsSelected = isSelected;
        if (previous.Text != snapshot.Text) OnPropertyChanged(nameof(Text));
        var percentageChanged = !Nullable.Equals(previous.Percentage, snapshot.Percentage) ||
                                double.IsNaN(previous.Percentage.GetValueOrDefault());
        if (percentageChanged) OnPropertyChanged(nameof(Percentage));
        if (previous.VoteCount != snapshot.VoteCount || percentageChanged)
            OnPropertyChanged(nameof(ResultText));
        Refresh();
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanViewResults));
        OnPropertyChanged(nameof(CanShowVoters));
    }
}
