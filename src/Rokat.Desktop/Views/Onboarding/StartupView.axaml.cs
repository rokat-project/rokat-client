using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.ViewModels.Onboarding;
using Rokat.Desktop.ViewModels.Profile;
using Rokat.Desktop.Views.Profile;

namespace Rokat.Desktop.Views.Onboarding;

/// <summary>Hosts initial setup and profile recovery inside the application's single window.</summary>
public sealed partial class StartupView : UserControl
{
    private Func<Task>? _retryRecovery;
    private Func<Task>? _openProfileDirectory;

    public StartupView()
    {
        InitializeComponent();
        Resources["StartupOrbitHeight"] = 264d;
        SizeChanged += (_, args) =>
            Resources["StartupOrbitHeight"] = Math.Clamp(args.NewSize.Height * .36, 128, 264);
    }

    public void ShowOnboarding(OnboardingViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ClearRecoveryError();
        var view = new OnboardingView { DataContext = model };
        ContentHost.Content = view;
    }

    public void ShowUnlock(ProfileUnlockViewModel model, Func<Task> recover)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(recover);
        ClearRecoveryError();
        var view = new ProfileUnlockView { DataContext = model };
        view.RecoverRequested += (_, _) => UiEvent.Observe(recover());
        ContentHost.Content = view;
        UiMotion.Reveal(view, MotionEffect.Fade);
    }

    internal void ShowRecoveryError(Func<Task> retryRecovery, Func<Task> openProfileDirectory)
    {
        _retryRecovery = retryRecovery;
        _openProfileDirectory = openProfileDirectory;
        ContentHost.Content = null;
        RecoveryError.IsVisible = true;
        RetryButton.Focus();
    }

    private void ClearRecoveryError()
    {
        RecoveryError.IsVisible = false;
        _retryRecovery = null;
        _openProfileDirectory = null;
    }

    private void OnRetryRecovery(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(RetryRecoveryAsync());

    private async Task RetryRecoveryAsync()
    {
        if (_retryRecovery is not { } retry) return;
        RetryButton.IsEnabled = false;
        try
        {
            await retry();
        }
        finally
        {
            RetryButton.IsEnabled = true;
        }
    }

    private void OnOpenProfileDirectory(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(OpenProfileDirectoryAsync());

    private async Task OpenProfileDirectoryAsync()
    {
        if (_openProfileDirectory is { } open) await open();
    }

    private void OnClose(object? sender, RoutedEventArgs args)
    {
        (TopLevel.GetTopLevel(this) as Window)?.Close();
    }
}
