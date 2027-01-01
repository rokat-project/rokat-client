using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Applies presence immediately, independently of the profile decoration draft, and restores failed local saves.</summary>
public sealed partial class PresenceSelectorViewModel(Func<PresenceStatus, Task> save, PresenceStatus initial)
    : ObservableObject
{
    public IReadOnlyList<PresenceOption> Options { get; } =
    [
        new(PresenceStatus.Online), new(PresenceStatus.Away), new(PresenceStatus.DoNotDisturb),
        new(PresenceStatus.Invisible)
    ];

    private PresenceStatus _selected = initial;

    [ObservableProperty] public partial bool IsBusy { get; private set; }

    public TextValue? Error
    {
        get;
        private set
        {
            SetProperty(ref field, value);
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => Error is not null;

    public PresenceOption SelectedOption
    {
        get => Options.Single(option => option.Status == _selected);
        set
        {
            if (value is not null && value.Status != _selected && !IsBusy) _ = SelectAsync(value.Status);
        }
    }

    public void Synchronize(PresenceStatus status)
    {
        if (status == PresenceStatus.Offline || !Enum.IsDefined(status)) return;
        _selected = status;
        OnPropertyChanged(nameof(SelectedOption));
    }

    private async Task SelectAsync(PresenceStatus status)
    {
        IsBusy = true;
        Error = null;
        try
        {
            await save(status);
            Synchronize(status);
        }
        catch (OperationCanceledException)
        {
            OnPropertyChanged(nameof(SelectedOption));
        }
        catch (Exception)
        {
            Error = TextValue.Resource("PresenceSaveFailed");
            OnPropertyChanged(nameof(SelectedOption));
        }
        finally
        {
            IsBusy = false;
        }
    }
}
