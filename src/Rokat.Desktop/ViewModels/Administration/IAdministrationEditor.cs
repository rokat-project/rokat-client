using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Exposes the shared close and initialization lifecycle of editors opened over the active server.</summary>
internal interface IAdministrationEditor : IDisposable
{
    event EventHandler? CloseRequested;
    TextValue? UnsavedSection { get; }
    IRelayCommand CloseCommand { get; }
    Task InitializeAsync();
}
