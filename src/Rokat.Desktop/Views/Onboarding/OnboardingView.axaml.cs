using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.ViewModels.Onboarding;

namespace Rokat.Desktop.Views.Onboarding;

/// <summary>Presents welcome, connection, archive recovery and optional profile protection.</summary>
public sealed partial class OnboardingView : UserControl
{
    private OnboardingViewModel? _model;
    private Button? _returnFocus;
    private bool _updateQueued;
    private bool _sceneChanged;

    public OnboardingView()
    {
        InitializeComponent();
        SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Height < 690;
            var wide = args.NewSize.Width >= 800;
            ProfileLayout.Classes.Set("wide", wide);
            ProfileLayout.Classes.Set("compactStartup", wide ? compact : args.NewSize.Height < 750);
            StartupIllustration.Classes.Set("compactStartup", compact);
            WelcomeHeading.Classes.Set("compactStartup", compact);
            WelcomePage.Classes.Set("compactStartup", compact);
        };
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || _model is not { IsBusy: false } model) return;
            if (model.ShowNetworkRecovery) model.ToggleNetworkRecoveryCommand.Execute(null);
            else if (model is { IsImport: true, IsRecovery: false, CanGoBack: true }) model.BackCommand.Execute(null);
            else return;
            args.Handled = true;
        };
        DataContextChanged += (_, _) => ObserveModel();
        AttachedToVisualTree += (_, _) => ObserveModel();
        DetachedFromVisualTree += (_, _) => StopObservingModel();
    }

    private void ObserveModel()
    {
        StopObservingModel();
        if (!this.IsAttachedToVisualTree() || DataContext is not OnboardingViewModel model) return;
        _model = model;
        _model.PropertyChanged += OnModelChanged;
        UpdatePage(sceneChanged: true);
    }

    private void StopObservingModel()
    {
        if (_model is not { } model) return;
        model.PropertyChanged -= OnModelChanged;
        _model = null;
        _returnFocus = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(OnboardingViewModel.Step):
            case nameof(OnboardingViewModel.IsImport):
            case nameof(OnboardingViewModel.ShowNetworkRecovery):
                UpdatePage(sceneChanged: true);
                break;
            case nameof(OnboardingViewModel.HasExistingProfilesCompleted) when
                _model?.IsWelcome == true && !WelcomePage.IsKeyboardFocusWithin:
            case nameof(OnboardingViewModel.HasNetworkPreview):
            case nameof(OnboardingViewModel.ShowParticipation):
            case nameof(OnboardingViewModel.ShowProtectionFields):
            case nameof(OnboardingViewModel.ShowServerPassword) when _model?.ShowServerPassword == true:
            case nameof(OnboardingViewModel.IsArchivePasswordRequired):
                UpdatePage(sceneChanged: false);
                break;
        }
    }

    private void UpdatePage(bool sceneChanged)
    {
        if (sceneChanged)
        {
            PageScroll.Offset = default;
            UiMotion.Prepare(PageContent);
        }
        _sceneChanged |= sceneChanged;
        if (_updateQueued) return;
        _updateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _updateQueued = false;
            var reveal = _sceneChanged;
            _sceneChanged = false;
            if (reveal) UiMotion.Stop(PageContent);
            if (_model is not { } model || !this.IsAttachedToVisualTree()) return;
            if (reveal)
            {
                UiMotion.Reveal(model.IsWelcome ? WelcomePage : WizardPage);
            }

            Control target = model switch
            {
                { IsWelcome: true, NetworkImported: true, HasExistingProfilesCompleted: true } => ContinueProfileButton,
                { IsWelcome: true, ShowNetworkRecovery: true } when _returnFocus == ImportZipButton => ImportZipButton,
                { IsWelcome: true, ShowNetworkRecovery: true, HasNetworkPreview: true } => NetworkImportButton,
                { IsWelcome: true, ShowNetworkRecovery: true } => string.IsNullOrWhiteSpace(model.NetworkAddress)
                    ? NetworkAddressInput : NetworkCodeInput,
                { IsWelcome: true } => _returnFocus == ExistingProfileButton ? ExistingProfileButton : StartButton,
                { IsArchivePasswordRequired: true } => PasswordInput,
                { IsImport: true } => ChooseArchiveButton,
                { IsProfileSetup: true } => ProfileNameInput,
                { IsConnection: true, ShowServerPassword: true } => ServerPasswordInput,
                { IsConnection: true, ShowParticipation: true } => ParticipationDisclosure,
                { IsConnection: true } => ConnectionLinkInput,
                { ShowProtectionFields: true } => ProtectionPasswordInput,
                _ => WizardNextButton
            };
            _returnFocus = model switch
            {
                { IsImport: true } => ImportZipButton,
                { ShowNetworkRecovery: true } => ExistingProfileButton,
                _ => null
            };
            target.Focus();
        }, DispatcherPriority.Loaded);
    }
}
