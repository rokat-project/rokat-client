using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Updates;
using Rokat.Desktop.SingleInstance;
using Rokat.Media.Diagnostics;
using Rokat.Platform.Windows.Accessibility;
using Rokat.Platform.Windows.Shell;
using Rokat.PortableUpdate;
using Serilog;
using Serilog.Events;
using AvaloniaLogArea = Avalonia.Logging.LogArea;
using AvaloniaLogLevel = Avalonia.Logging.LogEventLevel;

namespace Rokat.Desktop;

/// <summary>Starts the single desktop process and Avalonia application lifetime.</summary>
internal static class Program
{
    internal static SingleInstanceCoordinator? InstanceCoordinator { get; private set; }
    private static Dispatcher? _dispatcher;

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--release-key-ids"])
        {
            foreach (var id in PortableUpdateEnvironment.GetReleaseKeyIds(typeof(Program).Assembly)) Console.WriteLine(id);
            return;
        }

        Log.Logger = DesktopLogging.CreateFallback();
        ClientFailureDiagnostics.FailureRecorded += DesktopLogging.WriteBoundaryFailure;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledProcessFailure;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskFailure;
        var operation = "ConfigureDesktopDataDirectory";
        try
        {
            var dataIndex = Array.IndexOf(args, "--data-directory");
            if (dataIndex >= 0)
            {
                if (dataIndex + 1 >= args.Length) throw new ArgumentException("--data-directory requires a path.");
                DesktopDataDirectory.Configure(args[dataIndex + 1]);
            }
            using var portableLease = PortableUpdateEnvironment.AcquireLease(
                DesktopDataDirectory.IsCustom ? DesktopDataDirectory.Root : null);

            DesktopLogging.TryEnableFiles();
            operation = "ConfigureNativeLibrarySearch";
            var librariesDirectory = Path.Combine(AppContext.BaseDirectory, "libs");
            if (Directory.Exists(librariesDirectory)) WindowsNativeLibrarySearch.AddDirectory(librariesDirectory);

            operation = "ActivateDesktopInstance";
            // Side-by-side portable acceptance runs must leave the owner's registered rokat:// handler intact.
            if (Environment.GetEnvironmentVariable("ROKAT_SKIP_URI_REGISTRATION") != "1")
                WindowsUriSchemeRegistration.RegisterIfAvailable(PortableUpdateEnvironment.GetLaunchPath() ?? Environment.ProcessPath);
            var activation = new DesktopActivation(ConnectionLinkActivation.FindCommandLineLink(args));
            if (!SingleInstanceCoordinator.TryStart(activation, out var coordinator) || coordinator is null) return;

            if (DesktopUpdateInstaller.TryApplyAtStartup(args))
            {
                coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            }
            InstanceCoordinator = coordinator;
            operation = "RunDesktopLifetime";
            using var accessibilityFilter = new WindowsAccessibilityFilter();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            operation = "CloseDesktopInstance";
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            ReportFailure(error, operation, LogEventLevel.Fatal);
            throw;
        }
        finally
        {
            InstanceCoordinator = null;
            if (_dispatcher is { } dispatcher) dispatcher.UnhandledException -= OnUnhandledDispatcherFailure;
            _dispatcher = null;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskFailure;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledProcessFailure;
            ClientFailureDiagnostics.FailureRecorded -= DesktopLogging.WriteBoundaryFailure;
            Log.CloseAndFlush();
        }
    }

    internal static void ObserveDispatcherFailures(Dispatcher dispatcher)
    {
        if (ReferenceEquals(_dispatcher, dispatcher)) return;
        if (_dispatcher is { } previous) previous.UnhandledException -= OnUnhandledDispatcherFailure;
        _dispatcher = dispatcher;
        dispatcher.UnhandledException += OnUnhandledDispatcherFailure;
    }

    private static void OnUnhandledProcessFailure(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception error)
            ReportFailure(error, "UnhandledDesktopProcess", LogEventLevel.Fatal);
    }

    private static void OnUnhandledDispatcherFailure(object sender, DispatcherUnhandledExceptionEventArgs args) =>
        ReportFailure(args.Exception, "UnhandledDesktopDispatcher", LogEventLevel.Error);

    private static void OnUnobservedTaskFailure(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        foreach (var error in args.Exception.Flatten().InnerExceptions)
            ReportFailure(error, "UnobservedDesktopTask", LogEventLevel.Error);
    }

    private static void ReportFailure(Exception error, string operation, LogEventLevel level)
    {
        try
        {
            Log.Logger.WriteSafeFailure(error, operation, level,
                stage: operation == "UnhandledDesktopDispatcher" ? DesktopLogging.DispatcherStage() : null);
        }
        catch
        {
            // The diagnostics handler must preserve the original exception and termination behavior.
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Rokat.Desktop/Assets/Fonts/Geist#Geist",
                FontFallbacks = [new FontFallback { FontFamily = App.EmojiFontFamily }]
            });

        if (OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("ROKAT_AVALONIA_COMPOSITION_SWAPCHAIN") == "1")
            builder.With(new Win32PlatformOptions { UseCompositionSwapChain = true });

        return Environment.GetEnvironmentVariable("ROKAT_AVALONIA_BINDING_LOGS") == "1"
            ? builder.LogToTrace(static area =>
                area == AvaloniaLogArea.Binding ? AvaloniaLogLevel.Debug : AvaloniaLogLevel.Warning)
            : builder.LogToTrace();
    }
}
