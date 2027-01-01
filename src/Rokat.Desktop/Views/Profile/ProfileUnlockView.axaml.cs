using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.ViewModels.Profile;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Shows the existing profile unlock form inside the startup window.</summary>
public sealed partial class ProfileUnlockView : UserControl
{
    private ProfileUnlockViewModel? _model;

    public ProfileUnlockView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ObserveModel();
        DataContextChanged += (_, _) => ObserveModel();
        DetachedFromVisualTree += (_, _) => StopObservingModel();
    }

    public event EventHandler? RecoverRequested;

    private void OnRecover(object? sender, RoutedEventArgs args) => RecoverRequested?.Invoke(this, EventArgs.Empty);

    private void ObserveModel()
    {
        StopObservingModel();
        if (!this.IsAttachedToVisualTree() || DataContext is not ProfileUnlockViewModel model) return;
        _model = model;
        model.PropertyChanged += OnModelChanged;
        FocusPassword();
    }

    private void StopObservingModel()
    {
        if (_model is not { } model) return;
        model.PropertyChanged -= OnModelChanged;
        _model = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ProfileUnlockViewModel.IsPasswordRequired)) FocusPassword();
    }

    private void FocusPassword()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_model is { IsPasswordRequired: true, IsBusy: false }) PasswordInput.Focus();
        }, DispatcherPriority.Loaded);
    }
}
