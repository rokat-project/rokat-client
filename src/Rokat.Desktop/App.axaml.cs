using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Application.Connections;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Media;
using Rokat.Client.Core.News;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Diagnostics;
using Rokat.Client.Transport.Http;
using Rokat.Client.Transport.Realtime;
using Rokat.Desktop.Diagnostics;
using Rokat.Desktop.Infrastructure;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Notifications;
using Rokat.Desktop.Services.Audio;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Themes;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.Views.Shell;
using Rokat.Media;
using Rokat.Media.Audio;
using Rokat.Media.Capture;
using Rokat.Media.Pion;
using Rokat.Media.Video;
using Rokat.Platform.Windows.Audio;
using Rokat.Platform.Windows.Input;
using Rokat.Platform.Windows.Video;
using Serilog;
using HttpAppApi = Rokat.Client.Transport.Http.HttpAppApi;
using VideoViewModel = Rokat.Desktop.ViewModels.Video.VideoViewModel;

namespace Rokat.Desktop;

/// <summary>Composes the desktop transport, protected context store and Avalonia shell.</summary>
public sealed partial class App : Application
{
    public static FontFamily EmojiFontFamily { get; } =
        new("avares://Rokat.Desktop/Assets/Fonts/Blobmoji2#Noto Color Emoji");

    private readonly ILogger _logger = Log.Logger;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ShortcutBindings.StartTracking();
        DesktopThemeOption.Nox.Apply(this);
        UiMotion.SetRequested(true);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Program.ObserveDispatcherFailures(Dispatcher.UIThread);
        ClientDiagnosticExport.StartRecording();
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = ProcessPriorityClass.High;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            _logger.WriteSafeFailure(exception, "SetDesktopProcessPriority");
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) StartDesktop(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyProfilePreferences()
    {
        var preferences = DesktopShellPreferences.Load();
        DesktopAppearanceResources.ApplyCornerRadius(this, preferences.ElementCornerRadius);
        UiScale.SetAutomatic(preferences.AutomaticUiScalingEnabled);
        ApplyProfileTheme(preferences);
    }

    private void ApplyProfileTheme(DesktopShellPreferences preferences)
    {
        DesktopThemeOption.FromId(preferences.ThemeId).Apply(this);
        UiMotion.SetRequested(preferences.AnimationsEnabled);
        Localization.LocalizationService.Current.ReloadLanguage();
    }

    private void ComposeDesktop(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        PasswordCredentialStore store, IHardwareFingerprintProvider hardware, ProfileEditorSnapshot localProfile,
        UpdateSettingsViewModel updates,
        ServerContext? onboardingContext = null, string? startupActivation = null)
    {
        var traffic = new NetworkTrafficMeter();
        var httpClient = new HttpClient(AppHttpResilience.CreateHandler(
            new NetworkTrafficHandler(ServerHttpTransport.CreateHandler(), traffic)))
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        var maintenanceHttpClient =
            new HttpClient(AppHttpResilience.CreateHandler(
                new NetworkTrafficHandler(ServerHttpTransport.CreateHandler(), traffic)))
            {
                Timeout = TimeSpan.FromSeconds(330)
            };
        var api = new HttpAppApi(httpClient, maintenanceHttpClient: maintenanceHttpClient);
        var serverApis = new ServerApiDependencies(api, api, api, api, api, api, api, api,
            api, api, api, api, api, api, api, api, ServerSetup: api);
        var diagnostics = new ServerDiagnostics(api);
        var coordinator = new ConnectionCoordinator(api, store, hardware);

        var contextManager = new ServerContextManager(coordinator, action =>
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.InvokeAsync(action).GetAwaiter().GetResult();
        });
        var officialNewsUrl = Environment.GetEnvironmentVariable("ROKAT_OFFICIAL_NEWS_URL") ?? "https://rokat.net/news.json";
        HttpClient? officialNewsHttp = null;
        IOfficialNewsSource? officialNewsSource = null;
        if (Uri.TryCreate(officialNewsUrl, UriKind.Absolute, out var officialAddress) &&
            OfficialNewsHttpSource.IsSupportedAddress(officialAddress))
        {
            officialNewsHttp = new HttpClient(ServerHttpTransport.CreatePublicHandler());
            officialNewsSource = new OfficialNewsHttpSource(officialNewsHttp, officialAddress, DesktopDataDirectory.File("official-news"));
        }

        var newsFeed = new NewsFeedClient(contextManager, api, api, officialNewsSource);
        var audioPreferences = DesktopAudioPreferences.Load();
        var notificationSettings = new DesktopNotificationSettingsViewModel(audioPreferences);
        var notifications = new DesktopNotificationService(notificationSettings);
        var notificationPreferences = new TextNotificationPreferences(DesktopDataDirectory.File("notifications.json"),
            DesktopProfileFiles.Adapter);
        var audioResources = new DesktopAudioResources();
        var otherApplicationsDucking = new DesktopOtherApplicationsDuckingController(
            new WindowsOtherApplicationsAudioDucking(error =>
                _logger.WriteSafeFailure(error, "OtherApplicationsDucking")));
        var mediaTransitions = new SemaphoreSlim(1, 1);
        var videoViewModel = new VideoViewModel(_logger, mediaTransitions, source => source == MediaTrackSource.Camera
            ? new FlashCapCameraCapture(maximumFramesPerSecond: 5)
            : new WindowsSourcePreviewCapture(), audioResources);
        IMessenger shellMessenger = new StrongReferenceMessenger();
        var viewModel = new MainWindowViewModel(diagnostics, coordinator, new ConnectionLinkParser(),
            _logger,
            serverApis, () => new SignalRTextRealtimeClient(trafficMeter: traffic), contextManager, notifications,
            notificationPreferences, audioResources, localProfile, shellMessenger, newsFeed: newsFeed,
            profileCredentialStore: store);
        viewModel.ConfigureDeviceSettings(api);
        viewModel.ConfigureNetwork(api);
        var appearanceResources = new DesktopAppearanceResources(viewModel.ShellPreferences);
        appearanceResources.ApplyInitialSettings();
        viewModel.AppearanceChanged += appearanceResources.Apply;
        ProfileMediaMotion.SetAllowed(viewModel.ProfileAnimationsAllowed);
        viewModel.ProfileAnimationsAllowedChanged += ProfileMediaMotion.SetAllowed;
        viewModel.ConfigureDesktopNotificationSettings(notificationSettings);
        var directMessages = new DirectMessageService(api, DesktopDataDirectory.Root, DesktopProfileFiles.Adapter,
            _logger, Localization.Strings.Get);
        notifications.AttachDirectMessages(directMessages);
        var voice = new ViewModels.Voice.VoiceViewModel(audioPreferences, async ct =>
        {
            var mixer = await audioResources.GetMixerAsync(ct).ConfigureAwait(false);
            return await Task.Run(async () =>
            {
                var pionDirectory = Path.Combine(AppContext.BaseDirectory, "libs", "pion");
                var session = PionMediaSession.Create(Directory.Exists(pionDirectory)
                    ? pionDirectory
                    : Path.Combine(AppContext.BaseDirectory, "pion"));
                session.StateChanged += (_, state) => ClientDiagnosticExport.RecordMediaState(state.State);
                session.Disconnected += (_, failure) =>
                    ClientDiagnosticExport.RecordMediaState(MediaConnectionState.Disconnected, failure.Reason);
                MiniAudioMicrophoneCapture? microphone = null;
                DpdfNetVoiceProcessor? processor = null;
                VoiceMediaCoordinator? pipeline = null;
                VideoMediaCoordinator? video = null;
                FlashCapCameraCapture? camera = null;
                WindowsGraphicsScreenCapture? screen = null;
                WindowsScreenAudioCapture? systemAudio = null;
                try
                {
                    microphone = new MiniAudioMicrophoneCapture();
                    processor = new DpdfNetVoiceProcessor();
                    pipeline = new VoiceMediaCoordinator(session, microphone, processor, mixer, false);
                    camera = new FlashCapCameraCapture();
                    screen = new WindowsGraphicsScreenCapture(reportGpuFallback: error => _logger.Warning(
                            "Screen GPU downscale unavailable; CPU scaling active. ErrorType={ErrorType} HResult={HResult}",
                            error.GetType().Name, error.HResult),
                        reportCaptureBorder: (captureId, sourceKind, diagnostic) => _logger.Write(
                            diagnostic.Outcome is "Allowed" or "PreferenceApplied"
                                ? Serilog.Events.LogEventLevel.Information
                                : Serilog.Events.LogEventLevel.Warning,
                            "Screen capture border: CaptureId={CaptureId} SourceKind={SourceKind} " +
                            "Stage={Stage} Outcome={Outcome} AccessStatus={AccessStatus} " +
                            "ErrorType={ErrorType} HResult={HResult} WindowsVersion={WindowsVersion}. " +
                            "PreferenceApplied does not guarantee an invisible border; Windows policy or another capture may require it",
                            captureId, sourceKind, diagnostic.Stage, diagnostic.Outcome, diagnostic.AccessStatus,
                            diagnostic.ErrorType, diagnostic.HResult, Environment.OSVersion.VersionString),
                        reportCaptureTiming: DesktopLogging.QueueScreenCaptureTiming);
                    systemAudio = new WindowsScreenAudioCapture();
                    video = new VideoMediaCoordinator(session, camera,
                        screen, systemAudio,
                        videoViewModel.CreatePresenter, pipeline,
                        useCpuScreenProcessing: () => viewModel.UseCpuScreenProcessing);
                    var media = new GlobalMediaCoordinator(api, session, pipeline,
                        new MiniAudioAudioDeviceService(microphone, mixer),
                        video: video);
                    otherApplicationsDucking.Attach(media);
                    return media;
                }
                catch
                {
                    // Every constructed native owner is attempted, including a partially composed graph.
                    if (video is not null)
                    {
                        await CleanupAsync(() => video.DisposeAsync().AsTask());
                    }
                    else
                    {
                        if (camera is not null) await CleanupAsync(() => camera.DisposeAsync().AsTask());
                        if (screen is not null) await CleanupAsync(() => screen.DisposeAsync().AsTask());
                        if (systemAudio is not null) await CleanupAsync(() => systemAudio.DisposeAsync().AsTask());
                    }

                    if (pipeline is not null)
                    {
                        await CleanupAsync(() => pipeline.DisposeAsync().AsTask());
                    }
                    else
                    {
                        processor?.Dispose();
                        if (microphone is not null) await CleanupAsync(() => microphone.DisposeAsync().AsTask());
                    }

                    await CleanupAsync(() => session.DisposeAsync().AsTask());
                    throw;

                    async Task CleanupAsync(Func<Task> action)
                    {
                        try
                        {
                            await action().ConfigureAwait(false);
                        }
                        catch (Exception cleanupError)
                        {
                            _logger.WriteSafeFailure(cleanupError, "MediaCompositionCleanup");
                        }
                    }
                }
            }, ct).ConfigureAwait(false);
        }, new WindowsGlobalHotkeyService(), _logger, mediaTransitions, videoViewModel, ct => Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            MiniAudioMicrophoneCapture? input = null;
            DpdfNetVoiceProcessor? processor = null;
            MiniAudioPlaybackMixer? output = null;
            try
            {
                input = new MiniAudioMicrophoneCapture();
                processor = new DpdfNetVoiceProcessor();
                output = new MiniAudioPlaybackMixer();
                return new MicrophoneTestSession(input, processor, output);
            }
            catch
            {
                try
                {
                    if (input is not null) await input.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        processor?.Dispose();
                    }
                    finally
                    {
                        if (output is not null) await output.DisposeAsync().ConfigureAwait(false);
                    }
                }

                throw;
            }
        }, ct), audioResources);
        viewModel.SetVoice(voice);
        directMessages.ConfigureCalls(voice.GetDirectCallMediaAsync);
        viewModel.ConfigureDirectMessages(directMessages);
        window.DataContext = viewModel;
        notifications.AttachScreens(window.Screens);
        notifications.RegisterOperationHost();
        notifications.SetWindowInBackground(!window.IsVisible || window.WindowState == WindowState.Minimized);
        viewModel.UpdateNewsWindowVisibility(window.IsVisible && window.WindowState != WindowState.Minimized);
        viewModel.SetDirectMessageWindowForeground(() => window is { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized });
        window.Activated += (_, _) => viewModel.OnDirectMessageWindowActivated();
        window.Deactivated += (_, _) => viewModel.OnDirectMessageWindowVisibilityChanged();
        var taskbarBadge = new DesktopTaskbarBadge(window, viewModel, _logger);
        var shellLifetime = viewModel.ShellLifetime;
        var shellClosed = false;
        window.Closed += (_, _) => shellClosed = true;
        window.PropertyChanged += (_, args) =>
        {
            if (!(args.Property == Visual.IsVisibleProperty || args.Property == Window.WindowStateProperty)) return;

            videoViewModel.SetVideoVisible(window.IsVisible && window.WindowState != WindowState.Minimized);
            viewModel.UpdateNewsWindowVisibility(window.IsVisible && window.WindowState != WindowState.Minimized);
            notifications.SetWindowInBackground(!window.IsVisible || window.WindowState == WindowState.Minimized);
            viewModel.OnDirectMessageWindowVisibilityChanged();
        };
        var tray = new DesktopTrayController(window, () => desktop.Shutdown(), shellMessenger, viewModel.ExitAsync,
            () => viewModel.ShellPreferences.CloseApplicationOnWindowClose, viewModel.ConfirmExitAsync);
        viewModel.ConfigureUpdates(updates, tray.ExitAfterConfirmation);
        tray.Initialize();
        voice.CurrentVoiceChanged += OnCurrentVoiceChanged;

        desktop.Exit += (_, _) =>
        {
            voice.CurrentVoiceChanged -= OnCurrentVoiceChanged;
            taskbarBadge.Dispose();
            tray.Dispose();
            otherApplicationsDucking.Dispose();
            // Normal Exit awaits cleanup while the dispatcher is alive. During OS shutdown,
            // close the microphone gate immediately and never block a stopped dispatcher.
            voice.BeginShutdown();
            var voiceCleanupCompleted = voice.CleanupCompleted;
            _ = CleanupOnExitAsync();

            viewModel.AppearanceChanged -= appearanceResources.Apply;
            viewModel.ProfileAnimationsAllowedChanged -= ProfileMediaMotion.SetAllowed;
            appearanceResources.StopReadabilityUpdates();
            viewModel.Dispose();
            notifications.Dispose();
            viewModel.ShellPreferences.FlushForShutdown();
            DesktopProfileFiles.Close();
            httpClient.Dispose();
            maintenanceHttpClient.Dispose();
            officialNewsHttp?.Dispose();
            return;

            async Task CleanupOnExitAsync()
            {
                if (!voiceCleanupCompleted)
                    try
                    {
                        await voice.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.WriteSafeFailure(exception, "VoiceCleanup");
                    }

                try
                {
                    await audioResources.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.WriteSafeFailure(exception, "DesktopAudioCleanup");
                }
            }
        };
        _ = InitializeShellAsync();
        return;

        async Task InitializeShellAsync()
        {
            try
            {
                // Let initial layout/render and input finish before optional startup.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, shellLifetime);
                if (shellClosed) return;
                shellLifetime.ThrowIfCancellationRequested();
                viewModel.StartBackgroundServices();
                viewModel.StartNetworkTelemetry(traffic);
                await viewModel.RestoreSavedContextsAsync();
                if (shellClosed) return;
                shellLifetime.ThrowIfCancellationRequested();
                if (onboardingContext is not null)
                    await viewModel.AdoptOnboardingConnectionAsync(onboardingContext);
                if (shellClosed) return;
                shellLifetime.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(startupActivation))
                    await viewModel.ActivateAsync(startupActivation);
            }
            catch (OperationCanceledException) when (shellLifetime.IsCancellationRequested || shellClosed)
            {
            }
            catch (Exception exception)
            {
                _logger.WriteSafeFailure(exception, "DesktopShellStartup");
            }
        }

        void OnCurrentVoiceChanged(object? sender, EventArgs args)
        {
            tray.SetCurrentVoice(voice.HasVoice
                ? Localization.LocalizationService.Current.Render(voice.CurrentVoiceText)
                : null);
        }

    }
}
