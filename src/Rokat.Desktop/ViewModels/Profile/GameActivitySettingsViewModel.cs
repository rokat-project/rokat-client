using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.GameActivity.Catalog;
using Serilog;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Edits game detection privacy and manual mappings saved in the local profile.</summary>
public sealed partial class GameActivitySettingsViewModel : ObservableObject, IDisposable
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<ManualGameProcess>>> _runningGameProvider;
    private readonly Func<bool, IReadOnlyList<ManualGameMappingSnapshot>, CancellationToken, Task> _save;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private long _draftRevision;
    private bool _savedHidden;
    private IReadOnlyList<ManualGameMappingSnapshot> _savedGames;

    internal GameActivitySettingsViewModel(ProfileEditorSnapshot snapshot,
        Func<CancellationToken, Task<IReadOnlyList<ManualGameProcess>>> runningGameProvider,
        Func<bool, IReadOnlyList<ManualGameMappingSnapshot>, CancellationToken, Task> save)
    {
        _runningGameProvider = runningGameProvider;
        _save = save;
        _savedHidden = snapshot.HideGameActivity;
        _savedGames = snapshot.ManualGames ?? [];
        ManualGames.CollectionChanged += OnManualGamesChanged;
        RunningGames.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoRunningGames));
        Restore();
    }

    public ObservableCollection<ManualGameEditorItem> ManualGames { get; } = [];
    public ObservableCollection<ManualGameProcess> RunningGames { get; } = [];
    public ObservableCollection<GameProcessChoice> GameChoices { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    public partial bool HideGameActivity { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorIsValidation))]
    public partial TextValue? Error { get; set; }

    public bool ErrorIsValidation => Error is not null && Error.ResourceKey != "ProfileSaveFailed";

    [RelayCommand]
    private void DismissError() => Error = null;

    [RelayCommand]
    private void DismissGameError() => GameError = null;

    private void OnManualGamesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.OldItems is { } removed)
            foreach (ManualGameEditorItem item in removed) item.PropertyChanged -= OnGameEdited;
        if (args.NewItems is { } added)
            foreach (ManualGameEditorItem item in added) item.PropertyChanged += OnGameEdited;
        OnPropertyChanged(nameof(HasManualGames));
        OnPropertyChanged(nameof(HasChanges));
    }

    private void OnGameEdited(object? sender, PropertyChangedEventArgs args) => OnPropertyChanged(nameof(HasChanges));

    public bool HasChanges => HideGameActivity != _savedHidden || !ManualGames.Select(game =>
        new ManualGameMappingSnapshot(game.ExecutableName, game.Name.Trim(),
            string.IsNullOrWhiteSpace(game.LaunchUri) ? null : game.LaunchUri.Trim())).SequenceEqual(_savedGames);

    internal async Task<bool> SaveAsync()
    {
        if (IsBusy || _disposed) return false;
        if (!HasChanges) return true;
        IsBusy = true;
        Error = null;
        var token = _lifetime.Token;
        try
        {
            var hidden = HideGameActivity;
            var games = CreateGameMappings();
            await _save(hidden, games, token);
            if (token.IsCancellationRequested) return false;
            _savedHidden = hidden;
            _savedGames = games;
            OnPropertyChanged(nameof(HasChanges));
            return true;
        }
        catch (ProfileEditorValidationException error)
        {
            if (!token.IsCancellationRequested) Error = TextValue.Resource(error.ResourceKey);
            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "SaveGameActivitySettings", Serilog.Events.LogEventLevel.Error);
            if (!token.IsCancellationRequested) Error = TextValue.Resource("ProfileSaveFailed");
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal void Restore()
    {
        if (IsBusy || _disposed) return;
        ++_draftRevision;
        HideGameActivity = _savedHidden;
        foreach (var item in ManualGames) item.PropertyChanged -= OnGameEdited;
        ManualGames.Clear();
        foreach (var game in _savedGames)
            ManualGames.Add(new ManualGameEditorItem
            {
                ExecutableName = game.ExecutableName,
                Name = game.Name,
                LaunchUri = game.LaunchUri ?? string.Empty
            });
        CancelAddGame();
        Error = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ManualGames.CollectionChanged -= OnManualGamesChanged;
        foreach (var item in ManualGames) item.PropertyChanged -= OnGameEdited;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddManualGameCommand))]
    public partial ManualGameProcess? SelectedRunningGame { get; set; }

    [ObservableProperty] public partial GameProcessChoice? SelectedGameChoice { get; set; }
    [ObservableProperty] public partial string GameSearch { get; set; } = string.Empty;

    partial void OnSelectedGameChoiceChanged(GameProcessChoice? value) => SelectedRunningGame = value?.Process;
    partial void OnGameSearchChanged(string value) => RebuildGameChoices();

    private void RebuildGameChoices()
    {
        var selected = SelectedRunningGame;
        var draftName = ManualGameName;
        var search = GameSearch.Trim();
        var games = RunningGames.Where(game => search.Length == 0 ||
                game.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                game.ExecutableName.Contains(search, StringComparison.OrdinalIgnoreCase));
        GameChoices.Clear();
        bool? previousGroup = null;
        foreach (var game in games)
        {
            if (previousGroup != game.HasWindow)
            {
                var heading = game.HasWindow ? "ProfileGameWindows" : "ProfileGameBackground";
                GameChoices.Add(new GameProcessChoice(null, TextValue.Resource(heading)));
                previousGroup = game.HasWindow;
            }
            GameChoices.Add(new GameProcessChoice(game));
        }
        SelectedGameChoice = selected is null ? null : GameChoices.FirstOrDefault(choice => choice.Process == selected);
        SelectedRunningGame = SelectedGameChoice?.Process;
        if (SelectedRunningGame is not null) ManualGameName = draftName;
        OnPropertyChanged(nameof(HasNoGameSearchResults));
    }

    public bool HasNoGameSearchResults => RunningGames.Count > 0 && GameChoices.Count == 0;

    [ObservableProperty] public partial string ManualGameName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddManualGameCommand))]
    public partial bool IsAddingGame { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddManualGameCommand))]
    [NotifyPropertyChangedFor(nameof(HasNoRunningGames))]
    public partial bool IsRefreshingGames { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoRunningGames))]
    private partial bool HasScannedGames { get; set; }

    [ObservableProperty]
    public partial TextValue? GameError { get; set; }

    public bool HasManualGames => ManualGames.Count > 0;

    public bool HasNoRunningGames =>
        HasScannedGames && !IsRefreshingGames && RunningGames.Count == 0 && GameError is null;

    private ManualGameMappingSnapshot[] CreateGameMappings()
    {
        try
        {
            return [.. ManualGames.Select(game =>
            {
                var definition = new ManualGameDefinition(game.Name, game.LaunchUri);
                return new ManualGameMappingSnapshot(game.ExecutableName, definition.Name, definition.LaunchUri);
            })];
        }
        catch (ArgumentException)
        {
            throw new ProfileEditorValidationException("ProfileGameInvalid");
        }
    }

    [RelayCommand]
    private async Task RefreshRunningGamesAsync()
    {
        if (IsBusy || IsRefreshingGames || _disposed) return;
        IsRefreshingGames = true;
        GameError = null;
        var revision = _draftRevision;
        try
        {
            var games = await _runningGameProvider(_lifetime.Token);
            if (_disposed || revision != _draftRevision) return;
            var selectedExecutable = SelectedRunningGame?.ExecutableName;
            var draftName = ManualGameName;
            RunningGames.Clear();
            foreach (var game in games.DistinctBy(game => game.ExecutableName, StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(game => game.HasWindow)
                         .ThenBy(game => game.DisplayName, StringComparer.CurrentCulture)) RunningGames.Add(game);
            SelectedRunningGame =
                RunningGames.FirstOrDefault(game =>
                    game.ExecutableName.Equals(selectedExecutable, StringComparison.OrdinalIgnoreCase));
            if (SelectedRunningGame is not null) ManualGameName = draftName;
            RebuildGameChoices();
            HasScannedGames = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "RefreshRunningGames");
            if (!_disposed && revision == _draftRevision) GameError = TextValue.Resource("ProfileGamesRefreshFailed");
        }
        finally
        {
            IsRefreshingGames = false;
            OnPropertyChanged(nameof(HasNoRunningGames));
        }
    }

    partial void OnSelectedRunningGameChanged(ManualGameProcess? value)
    {
        ManualGameName = value?.DisplayName ?? string.Empty;
    }

    [RelayCommand]
    private async Task BeginAddGameAsync()
    {
        ResetGamePicker();
        IsAddingGame = true;
        await RefreshRunningGamesAsync();
    }

    [RelayCommand]
    private void CancelAddGame()
    {
        ++_draftRevision;
        IsAddingGame = false;
        ResetGamePicker();
    }

    private void ResetGamePicker()
    {
        SelectedGameChoice = null;
        SelectedRunningGame = null;
        ManualGameName = string.Empty;
        GameSearch = string.Empty;
        GameError = null;
    }

    private bool CanRegisterGame()
    {
        return IsAddingGame && SelectedRunningGame is not null && !IsRefreshingGames &&
               RunningGames.Contains(SelectedRunningGame);
    }

    [RelayCommand(CanExecute = nameof(CanRegisterGame))]
    private void AddManualGame()
    {
        if (!CanRegisterGame() || SelectedRunningGame is not { } process) return;
        var name = string.IsNullOrWhiteSpace(ManualGameName) ? process.DisplayName : ManualGameName.Trim();
        var existing = ManualGames.FirstOrDefault(game =>
            game.ExecutableName.Equals(process.ExecutableName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) existing.Name = name;
        else ManualGames.Add(new ManualGameEditorItem { ExecutableName = process.ExecutableName, Name = name });
        CancelAddGame();
    }

    [RelayCommand]
    private void RemoveManualGame(ManualGameEditorItem? game)
    {
        if (game is not null) ManualGames.Remove(game);
    }
}
