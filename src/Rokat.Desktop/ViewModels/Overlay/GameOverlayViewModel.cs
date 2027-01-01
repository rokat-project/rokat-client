using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.ViewModels.Overlay;

/// <summary>Presents a bounded slice of the existing voice participants without changing their order on speech updates.</summary>
public sealed partial class GameOverlayViewModel : ObservableObject, IDisposable
{
    private readonly List<GameOverlayParticipantViewModel> _participants = [];
    private int _capacity = int.MaxValue;

    public ObservableCollection<GameOverlayParticipantViewModel> VisibleParticipants { get; } = [];
    internal int ParticipantCount => _participants.Count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemaining), nameof(RemainingText))]
    private partial int RemainingCount { get; set; }

    public bool HasRemaining => RemainingCount > 0;
    public TextValue RemainingText => RemainingSpeakingCount switch
    {
        0 => TextValue.Raw("+{0}", RemainingCount),
        var count when count % 10 == 1 && count % 100 != 11 =>
            TextValue.Resource("GameOverlayMoreSpeakingEndingOne", count),
        var count => TextValue.Resource("GameOverlayMoreSpeaking", count)
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemainingText))]
    internal partial int RemainingSpeakingCount { get; private set; }

    [ObservableProperty]
    public partial double BackgroundOpacity { get; set; } = GameOverlayPreferences.DefaultBackgroundOpacityPercent / 100d;
    [ObservableProperty]
    public partial double Opacity { get; set; } = GameOverlayPreferences.DefaultOpacityPercent / 100d;

    internal void UpdateParticipants(IReadOnlyList<VoiceParticipantItem> current)
    {
        if (_participants.Count == current.Count)
        {
            var unchanged = true;
            for (var index = 0; index < current.Count && unchanged; index++)
                unchanged = ReferenceEquals(_participants[index].Participant, current[index]);
            if (unchanged) return;
        }

        foreach (var stale in _participants.Where(item => !current.Contains(item.Participant)).ToArray())
        {
            _participants.Remove(stale);
            stale.Participant.PropertyChanged -= OnParticipantChanged;
            stale.Dispose();
        }

        for (var index = 0; index < current.Count; index++)
        {
            var item = _participants.FirstOrDefault(item => ReferenceEquals(item.Participant, current[index]));
            if (item is null)
            {
                item = new GameOverlayParticipantViewModel(current[index]);
                item.Participant.PropertyChanged += OnParticipantChanged;
                _participants.Insert(index, item);
            }
            else if (_participants.IndexOf(item) != index)
            {
                _participants.Remove(item);
                _participants.Insert(index, item);
            }
        }

        UpdateVisibleParticipants();
    }

    internal void SetVisibleCapacity(int capacity)
    {
        if (_capacity == capacity) return;
        _capacity = capacity;
        UpdateVisibleParticipants();
    }

    private void UpdateVisibleParticipants()
    {
        var visible = _participants.OrderByDescending(item => item.Participant.IsLocal).Take(_capacity).ToArray();
        ObservableCollectionReconciler.Replace(VisibleParticipants, visible);

        RemainingCount = _participants.Count - visible.Length;
        UpdateHiddenSpeakers();
    }

    private void UpdateHiddenSpeakers()
    {
        RemainingSpeakingCount = HasRemaining
            ? _participants.Count(item => item.Participant.IsSpeaking && !VisibleParticipants.Contains(item))
            : 0;
    }

    private void OnParticipantChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(VoiceParticipantItem.IsLocal):
                UpdateVisibleParticipants();
                break;
            case nameof(VoiceParticipantItem.IsSpeaking):
                UpdateHiddenSpeakers();
                break;
        }
    }

    public void Dispose()
    {
        VisibleParticipants.Clear();
        foreach (var participant in _participants)
        {
            participant.Participant.PropertyChanged -= OnParticipantChanged;
            participant.Dispose();
        }
        _participants.Clear();
    }
}

/// <summary>Derives overlay indicators from the shared voice participant state without another media session.</summary>
public sealed class GameOverlayParticipantViewModel : ObservableObject, IDisposable
{
    public GameOverlayParticipantViewModel(VoiceParticipantItem participant)
    {
        Participant = participant;
        Participant.PropertyChanged += OnParticipantChanged;
    }

    public VoiceParticipantItem Participant { get; }

    public TextValue DisplayLabel => Participant.IsLocal ? TextValue.Resource("UiYou") : Participant.DisplayName;

    public LucideIconKind MicrophoneIcon => (Participant.IsDeafened, Participant.MicrophoneState) switch
    {
        (true, _) or (_, VoiceMicrophoneState.Muted or VoiceMicrophoneState.PushToTalkWaiting) => LucideIconKind.MicOff,
        (_, VoiceMicrophoneState.Open or VoiceMicrophoneState.Published) => LucideIconKind.Mic,
        _ => LucideIconKind.CircleQuestionMark
    };

    public bool IsMicrophoneActive => MicrophoneIcon == LucideIconKind.Mic;

    private void OnParticipantChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(VoiceParticipantItem.DisplayName) or nameof(VoiceParticipantItem.IsLocal))
            OnPropertyChanged(nameof(DisplayLabel));
        if (args.PropertyName is not (nameof(VoiceParticipantItem.MicrophoneState) or nameof(VoiceParticipantItem.IsDeafened))) return;

        OnPropertyChanged(nameof(MicrophoneIcon));
        OnPropertyChanged(nameof(IsMicrophoneActive));
    }

    public void Dispose()
    {
        Participant.PropertyChanged -= OnParticipantChanged;
    }
}
