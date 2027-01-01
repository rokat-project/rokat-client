using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the temporary voice room form draft and one create-and-join attempt.</summary>
public sealed partial class TemporaryRoomCreateViewModel(string initialName, Func<bool> canCreateRoom,
    Func<string, CancellationToken, Task<(bool Created, TextValue Error)>> createRoom, Action cancel)
    : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string Name { get; set; } = initialName;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    [NotifyPropertyChangedFor(nameof(CreateAction))]
    public partial bool IsCreating { get; set; }

    [ObservableProperty] public partial TextValue Error { get; set; } = string.Empty;

    public TextValue CreateAction => TextValue.Resource(
        IsCreating ? "TemporaryRoomCreating" : "TemporaryRoomCreateAndJoin");

    public void RefreshAvailability()
    {
        CreateCommand.NotifyCanExecuteChanged();
    }

    private bool CanCreate()
    {
        return !_disposed && canCreateRoom() && !IsCreating &&
               !string.IsNullOrWhiteSpace(Name) && Name.Trim().Length <= 128;
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        if (!CanCreate()) return;
        var name = Name.Trim();
        IsCreating = true;
        Error = string.Empty;
        try
        {
            var result = await createRoom(name, _lifetime.Token).ConfigureAwait(true);
            if (_lifetime.IsCancellationRequested) return;
            if (result.Created)
            {
                cancel();
                return;
            }

            Error = result.Error;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (!_disposed) IsCreating = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        cancel();
    }

    private bool CanCancel()
    {
        return !_disposed && !IsCreating;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
