using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Rokat.Client.Application.Connections;
using Rokat.Client.Application.Network;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Http;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Notifications;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.Services.Statistics;
using Rokat.Desktop.SingleInstance;
using Rokat.Desktop.ViewModels.Onboarding;
using Rokat.Desktop.ViewModels.Profile;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.Views.Onboarding;
using Rokat.Desktop.Views.Shell;
using Rokat.Platform.Windows.Connections;
using Rokat.PortableUpdate;

namespace Rokat.Desktop;

public sealed partial class App
{
    private void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var hardware = new WindowsHardwareFingerprintProvider();
        var deviceUnlock = new ProfileDeviceUnlock(hardware);
        var storePath = DesktopDataDirectory.File("contexts.dat");
        var store = new PasswordCredentialStore(storePath, deviceUnlock);
        var instance = Program.InstanceCoordinator;
        var pendingLink = instance?.InitialActivation.ConnectionLink;
        var startupLifetime = new CancellationTokenSource();
        var startupToken = startupLifetime.Token;
        var window = new MainWindow { Icon = DesktopIcon.Create() };
        var startupNotifications = new DesktopNotificationService(
            new DesktopNotificationSettingsViewModel(new DesktopAudioPreferences()));
        startupNotifications.AttachScreens(window.Screens);
        startupNotifications.RegisterOperationHost();
        StartupView? startupView = new();
        var updates = CreateUpdates(window);
        window.ShowStartup(startupView, updates);
        desktop.MainWindow = window;

        OnboardingState? state = null;
        ProfileUnlockViewModel? unlock = null;
        OnboardingViewModel? onboarding = null;
        HttpClient? onboardingHttp = null;
        var shellOpening = false;
        var shellOpened = false;
        var interactive = false;
        var closePending = false;

        if (instance is not null) instance.ActivationReceived += OnActivationReceived;
        window.Opened += OnInitialWindowOpened;
        window.Closing += OnStartupClosing;
        desktop.Exit += (_, _) =>
        {
            startupNotifications.Dispose();
            updates.Dispose();
            if (instance is not null) instance.ActivationReceived -= OnActivationReceived;
            startupLifetime.Cancel();
            startupLifetime.Dispose();
            unlock?.Dispose();
            _ = CloseStartupAsync();
        };
        return;

        void OnStartupClosing(object? sender, WindowClosingEventArgs args) =>
            UiEvent.Observe(ClosePendingStartupAsync(args));

        async Task ClosePendingStartupAsync(WindowClosingEventArgs args)
        {
            if (shellOpened || args.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
                return;
            if (!closePending && onboarding is not { IsBusy: true }) return;
            args.Cancel = true;
            if (closePending) return;
            closePending = true;
            try
            {
                // Start both shutdowns before yielding the dispatcher. Onboarding owns a separate lifetime.
                await Task.WhenAll(startupLifetime.CancelAsync(), DisposeOnboardingAsync());
            }
            finally
            {
                closePending = false;
                Dispatcher.UIThread.Post(window.Close);
            }
        }

        void OnInitialWindowOpened(object? sender, EventArgs args)
        {
            window.Opened -= OnInitialWindowOpened;
            UiEvent.Observe(OpenStartupProfileAsync());
        }

        void OnInteractiveScreenReady()
        {
            if (interactive) return;
            interactive = true;
            // Wait for layout of the first usable screen. The splash alone cannot confirm a successful trial.
            Dispatcher.UIThread.Post(() => UiEvent.Observe(ConfirmStartupAsync()), DispatcherPriority.Background);
        }

        async Task ConfirmStartupAsync()
        {
            if (startupToken.IsCancellationRequested || closePending) return;
            try { await PortableUpdateEnvironment.MarkReadyAsync(startupToken); }
            catch (OperationCanceledException) when (startupToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _logger.WriteSafeFailure(error, "ConfirmPortableUpdate");
            }
            if (!startupToken.IsCancellationRequested) updates.Start();
        }

        async Task OpenStartupProfileAsync()
        {
            try
            {
                await Task.Run(() => ProfileArchiveImporter.RecoverInterruptedReplacement(
                    DesktopDataDirectory.Root, DesktopProfileFiles.IsManaged), startupToken);
                // Invitation previews can run during onboarding, before the shell restores saved contexts.
                foreach (var pin in await store.LoadTrustPinsAsync(startupToken))
                {
                    if (pin.Retired) ServerHttpTransport.TrustHistoricalIdentity(pin.Address, pin.InstanceId, pin.IdentityKey);
                    else ServerHttpTransport.Trust(pin.Address, pin.InstanceId, pin.IdentityKey);
                }
                startupToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (startupToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                          or AppApiException { ServerCode: "ServerIdentityMismatch" })
            {
                _logger.WriteSafeFailure(error, "ResumeProfileReplacement");
                startupView!.ShowRecoveryError(OpenStartupProfileAsync, () => window.LaunchUriIfAvailableAsync(
                    new Uri(Path.GetFullPath(DesktopDataDirectory.Root) + Path.DirectorySeparatorChar),
                    exception => _logger.WriteSafeFailure(exception, "OpenProfileDirectory")));
                return;
            }

            if (store.Exists) await ShowUnlockAsync();
            else await ShowOnboardingAsync();
        }

        void OnActivationReceived(object? sender, DesktopActivation activation)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (startupToken.IsCancellationRequested) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                if (!window.IsVisible) window.Show();
                window.Activate();
                if (activation.ConnectionLink is not { } link) return;
                if (shellOpened)
                {
                    if (window.DataContext is MainWindowViewModel { ShellLifetime.IsCancellationRequested: false } model)
                        _ = model.ActivateAsync(link);
                }
                else
                {
                    pendingLink = link;
                    onboarding?.AcceptActivation(link);
                }
            });
        }

        async Task ShowUnlockAsync()
        {
            var model = new ProfileUnlockViewModel(store, address => window.LaunchUriIfAvailableAsync(address,
                error => _logger.WriteSafeFailure(error, "OpenProfileDirectory")));
            unlock = model;
            model.Unlocked += (_, _) =>
            {
                state = OnboardingState.Load();
                ApplyProfilePreferences();
                if (state.Completed) UiEvent.Observe(OpenShellAsync());
                else
                {
                    DisposeUnlock();
                    _ = ShowOnboardingAsync(credentialsReady: true);
                }
            };
            startupView!.ShowUnlock(model, async () =>
            {
                if (!ReferenceEquals(unlock, model) || model.IsBusy || shellOpening) return;
                try
                {
                    DisposeUnlock();
                    var previousStore = store;
                    store = new PasswordCredentialStore(storePath, deviceUnlock);
                    await previousStore.DisposeAsync();
                    if (startupToken.IsCancellationRequested) return;
                    DesktopProfileFiles.Close();
                    await ShowOnboardingAsync(restoringProfile: true);
                }
                catch (OperationCanceledException) when (startupToken.IsCancellationRequested)
                {
                    // Startup has been closed while the recovery view was opening.
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _logger.WriteSafeFailure(error, "RecoverProfile");
                    await DisposeOnboardingAsync();
                    if (startupToken.IsCancellationRequested || shellOpened) return;
                    startupView?.ShowRecoveryError(OpenStartupProfileAsync, () => window.LaunchUriIfAvailableAsync(
                        new Uri(Path.GetFullPath(DesktopDataDirectory.Root) + Path.DirectorySeparatorChar),
                        exception => _logger.WriteSafeFailure(exception, "OpenProfileDirectory")));
                }
            });
            await model.InitializeAsync();
            if (ReferenceEquals(unlock, model) && model.IsWaitingForPassword) OnInteractiveScreenReady();
        }

        async Task ShowOnboardingAsync(bool credentialsReady = false, bool restoringProfile = false)
        {
            var onboardingState = restoringProfile ? new OnboardingState() : state ??= OnboardingState.Load();
            onboardingHttp = new HttpClient(AppHttpResilience.CreateHandler(
                ServerHttpTransport.CreateHandler()))
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            var onboardingApi = new HttpAppApi(onboardingHttp);
            var connections = new ConnectionCoordinator(onboardingApi, store, hardware);

            var model = new OnboardingViewModel(store, onboardingState, credentialsReady,
                connections.ConnectAsync, connections.DisconnectAsync, deviceUnlock,
                pickProfileArchive: window.PickProfileArchiveToOpenAsync,
                readClipboardText: window.TryReadClipboardTextAsync,
                restoringProfile: restoringProfile,
                networkRecovery: new NetworkRecoveryService(onboardingApi, onboardingApi, store),
                readServer: onboardingApi.GetServerInfoAsync,
                connectVerified: connections.ConnectAsync,
                connectExisting: connections.ConnectExistingProfileAsync,
                readDisplay: () =>
                {
                    var screen = window.Screens.ScreenFromWindow(window);
                    return screen is null ? null :
                        (Math.Min(screen.Bounds.Width, screen.Bounds.Height), screen.Scaling);
                });
            model.ProfileEditor.SetImagePicker(window.PickProfileImageAsync);
            onboarding = model;
            model.AcceptActivation(pendingLink);
            model.ProfileRestored += (_, _) => ApplyProfileTheme(DesktopShellPreferences.Load());
            model.Completed += (_, _) =>
            {
                ApplyProfilePreferences();
                UiEvent.Observe(OpenShellAsync(model.ConnectedContext));
            };
            model.ReturnToUnlockRequested += (_, _) =>
            {
                _ = DisposeOnboardingAsync();
                _ = ShowUnlockAsync();
            };
            startupView!.ShowOnboarding(model);
            await model.InitializeAsync();
            if (ReferenceEquals(onboarding, model) && model.Error is null) OnInteractiveScreenReady();
        }

        async Task OpenShellAsync(ServerContext? connected = null)
        {
            if (shellOpened || shellOpening || startupToken.IsCancellationRequested) return;
            shellOpening = true;
            try
            {
                // profile.json can contain several MiB of embedded images.
                var profile = await Task.Run(() => DesktopLocalProfile.Load().Snapshot, startupToken);
                await ClientCache.Shared.InitializeAsync(startupToken);
                startupToken.ThrowIfCancellationRequested();
                if (onboarding?.WasImported == true)
                    Localization.LocalizationService.Current.Language =
                        Environment.GetEnvironmentVariable("ROKAT_LOAD_LANGUAGE") ?? Localization.LanguagePreferences.Load();
                if (onboarding?.ConsumedActivationLink is { } consumed &&
                    string.Equals(consumed, pendingLink?.Trim(), StringComparison.Ordinal))
                    pendingLink = null;
                ComposeDesktop(desktop, window, store, hardware, profile, updates, connected, pendingLink);
                startupNotifications.Dispose();
                shellOpened = true;
                _ = ClientInstallationStatistics.Start(OnboardingState.Load(), startupToken);
                await window.RevealWorkspaceAsync();
                OnInteractiveScreenReady();
                startupView = null;
                pendingLink = null;
                DisposeUnlock();
                await DisposeOnboardingAsync();
            }
            catch (OperationCanceledException) when (startupToken.IsCancellationRequested)
            {
            }
            finally
            {
                shellOpening = false;
            }
        }

        void DisposeUnlock()
        {
            unlock?.Dispose();
            unlock = null;
        }

        async Task DisposeOnboardingAsync()
        {
            var model = onboarding;
            var http = onboardingHttp;
            onboarding = null;
            onboardingHttp = null;
            try
            {
                if (model is not null) await model.DisposeAsync();
            }
            finally
            {
                http?.Dispose();
            }
        }

        async Task CloseStartupAsync()
        {
            await DisposeOnboardingAsync();
            await store.DisposeAsync();
            if (!shellOpened) DesktopProfileFiles.Close();
        }
    }
}
