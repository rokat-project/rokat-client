using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.GameActivity;

namespace Rokat.Desktop.ViewModels.Overlay;

/// <summary>Edits an isolated overlay draft while the running overlay reads the last saved snapshot.</summary>
public sealed partial class GameOverlaySettingsViewModel : ObservableObject
{
    private readonly HashSet<string> _disabledGames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledGames = new(StringComparer.Ordinal);

    public GameOverlaySettingsViewModel(GameOverlaySettingsSnapshot applied)
    {
        Applied = applied;
        BeginEdit();
    }

    public GameOverlaySettingsSnapshot Applied { get; private set; }
    public event EventHandler? Saved;
    public ObservableCollection<OverlayGameItem> RunningGames { get; } = [];
    public bool HasNoRunningGames => RunningGames.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveFailed))]
    public partial TextValue? SaveError { get; private set; }

    public bool SaveFailed => SaveError is not null;

    [RelayCommand]
    private void DismissSaveError() => SaveError = null;

    public bool Enabled
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) DraftChanged();
        }
    }

    public double OffsetX
    {
        get;
        set
        {
            if (!double.IsFinite(value) || !SetProperty(ref field, Math.Clamp(value, 0, 100_000))) return;
            DraftChanged();
        }
    }

    public double? OffsetY
    {
        get;
        set
        {
            if (value is { } top && !double.IsFinite(top)) return;
            if (!SetProperty(ref field, value is { } offset ? Math.Clamp(offset, 0, 100_000) : null)) return;
            DraftChanged();
        }
    }

    public int BackgroundTransparencyPercent
    {
        get;
        set
        {
            if (!SetProperty(ref field, Math.Clamp(value, 0, 100))) return;
            OnPropertyChanged(nameof(BackgroundOpacity));
            DraftChanged();
        }
    }

    public int TransparencyPercent
    {
        get;
        set
        {
            if (!SetProperty(ref field, Math.Clamp(value, 0, 100))) return;
            OnPropertyChanged(nameof(Opacity));
            DraftChanged();
        }
    }

    public int ScalePercent
    {
        get;
        set
        {
            if (!SetProperty(ref field, Math.Clamp(value, 50, 200))) return;
            OnPropertyChanged(nameof(OverlayScale));
            DraftChanged();
        }
    }

    public double Opacity => (100 - TransparencyPercent) / 100d;
    public double OverlayScale => ScalePercent / 100d;
    public double BackgroundOpacity => (100 - BackgroundTransparencyPercent) / 100d;

    public bool HasChanges => Enabled != Applied.Enabled || !OffsetX.Equals(Applied.OffsetX) ||
                              !Nullable.Equals(OffsetY, Applied.OffsetY) ||
                              BackgroundTransparencyPercent != 100 - Applied.BackgroundOpacityPercent ||
                              TransparencyPercent != 100 - Applied.OpacityPercent ||
                              ScalePercent != Applied.ScalePercent ||
                              !_disabledGames.SetEquals(Applied.DisabledGames) ||
                              !_enabledGames.SetEquals(Applied.EnabledGames);

    private void BeginEdit()
    {
        _disabledGames.Clear();
        _disabledGames.UnionWith(Applied.DisabledGames);
        _enabledGames.Clear();
        _enabledGames.UnionWith(Applied.EnabledGames);
        Enabled = Applied.Enabled;
        OffsetX = Applied.OffsetX;
        OffsetY = Applied.OffsetY;
        BackgroundTransparencyPercent = 100 - Applied.BackgroundOpacityPercent;
        TransparencyPercent = 100 - Applied.OpacityPercent;
        ScalePercent = Applied.ScalePercent;
        foreach (var game in RunningGames) game.SetEnabled(IsEnabled(game.ApplicationId, game.EnabledByDefault));
        SaveError = null;
        DraftChanged();
    }

    [RelayCommand(CanExecute = nameof(HasChanges))]
    public void Cancel()
    {
        BeginEdit();
    }

    [RelayCommand(CanExecute = nameof(HasChanges))]
    public void Save()
    {
        Save(CaptureDraft());
    }

    /// <summary>Captures the overlay values belonging to the current save operation.</summary>
    internal GameOverlaySettingsSnapshot CaptureDraft()
    {
        return new GameOverlayPreferences
        {
            Enabled = Enabled,
            OffsetX = OffsetX,
            OffsetY = OffsetY,
            BackgroundOpacityPercent = 100 - BackgroundTransparencyPercent,
            OpacityPercent = 100 - TransparencyPercent,
            ScalePercent = ScalePercent,
            DisabledGames = [with(StringComparer.Ordinal), .. _disabledGames],
            EnabledGames = [with(StringComparer.Ordinal), .. _enabledGames]
        }.Snapshot();
    }

    /// <summary>Applies the captured values while retaining any newer edits in the draft.</summary>
    internal void Save(GameOverlaySettingsSnapshot snapshot)
    {
        SaveError = null;
        var preferences = new GameOverlayPreferences
        {
            Enabled = snapshot.Enabled,
            OffsetX = snapshot.OffsetX,
            OffsetY = snapshot.OffsetY,
            BackgroundOpacityPercent = snapshot.BackgroundOpacityPercent,
            OpacityPercent = snapshot.OpacityPercent,
            ScalePercent = snapshot.ScalePercent,
            DisabledGames = [with(StringComparer.Ordinal), .. snapshot.DisabledGames],
            EnabledGames = [with(StringComparer.Ordinal), .. snapshot.EnabledGames]
        };
        SaveError = preferences.Save() ? null : TextValue.Resource("GameOverlaySaveFailed");
        if (SaveFailed) return;
        Applied = preferences.Snapshot();
        OnPropertyChanged(nameof(Applied));
        DraftChanged();
        Saved?.Invoke(this, EventArgs.Empty);
    }

    internal void ReportPartialSave()
    {
        if (SaveFailed) SaveError = TextValue.Resource("GameSettingsPartialSaveFailed");
    }

    [RelayCommand]
    private void ResetPosition()
    {
        OffsetX = GameOverlaySettingsSnapshot.DefaultOffsetX;
        OffsetY = null;
    }

    public void UpdateRunningGames(IReadOnlyList<RunningGameSnapshot> games)
    {
        var hadNoRunningGames = HasNoRunningGames;
        var unique = games.GroupBy(game => game.ApplicationId, StringComparer.Ordinal)
            .Select(group => group.First()).OrderBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var identities = unique.Select(game => game.ApplicationId).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in RunningGames.Where(game => !identities.Contains(game.ApplicationId)).ToArray())
            RunningGames.Remove(stale);
        for (var index = 0; index < unique.Length; index++)
        {
            var game = unique[index];
            var item = RunningGames.FirstOrDefault(candidate => candidate.ApplicationId == game.ApplicationId);
            if (item is null || item.EnabledByDefault != game.OverlayEnabledByDefault)
            {
                if (item is not null) RunningGames.Remove(item);
                item = new OverlayGameItem(game.ApplicationId, game.Name, IsEnabled(game.ApplicationId, game.OverlayEnabledByDefault),
                    SetGameEnabled, game.OverlayEnabledByDefault);
                RunningGames.Insert(index, item);
            }
            else
            {
                item.Name = game.Name;
                var previousIndex = RunningGames.IndexOf(item);
                if (previousIndex != index) RunningGames.Move(previousIndex, index);
            }
        }

        if (hadNoRunningGames != HasNoRunningGames)
            OnPropertyChanged(nameof(HasNoRunningGames));
    }

    private bool IsEnabled(string id, bool enabledByDefault) =>
        GameOverlaySettingsSnapshot.AllowsGame(id, enabledByDefault, _enabledGames, _disabledGames);

    private void SetGameEnabled(string applicationId, bool enabled, bool enabledByDefault)
    {
        _disabledGames.Remove(applicationId);
        _enabledGames.Remove(applicationId);
        // Returning to an untouched default should not create a preference just by toggling twice.
        if (enabled != enabledByDefault || Applied.EnabledGames.Contains(applicationId) ||
            Applied.DisabledGames.Contains(applicationId))
            (enabled ? _enabledGames : _disabledGames).Add(applicationId);
        DraftChanged();
    }

    private void DraftChanged()
    {
        SaveError = null;
        OnPropertyChanged(nameof(HasChanges));
        SaveCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Represents one currently running game and edits its persistent overlay exception in the draft.</summary>
public sealed partial class OverlayGameItem(
    string applicationId,
    string name,
    bool enabled,
    Action<string, bool, bool> changed,
    bool enabledByDefault = true) : ObservableObject
{
    private bool _isEnabled = enabled;
    public string ApplicationId { get; } = applicationId;
    public bool EnabledByDefault { get; } = enabledByDefault;
    public bool ShowCompatibilityWarning => !EnabledByDefault;

    [ObservableProperty] public partial string Name { get; internal set; } = name;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value)) changed(ApplicationId, value, EnabledByDefault);
        }
    }

    internal void SetEnabled(bool value)
    {
        SetProperty(ref _isEnabled, value, nameof(IsEnabled));
    }
}
