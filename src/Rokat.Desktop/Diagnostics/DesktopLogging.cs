using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.ViewModels.Files;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Media.Diagnostics;
using Rokat.Platform.Windows.Video;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Configures the process logger before desktop startup and provides a safe fallback.</summary>
internal static class DesktopLogging
{
    internal static string? DispatcherStage()
    {
        try
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                { MainWindow: { DataContext: MainWindowViewModel { IsCatalogOpen: true, Chat.Catalog: { } catalog } } window })
                return CatalogStage(window, catalog);
        }
        catch
        {
            // Reading the damaged visual tree must never prevent the original failure from being logged.
        }

        return null;
    }

    internal static string CatalogStage(TopLevel window, FileCatalogViewModel catalog)
    {
        // Never log a control's content, file name, path, or search text.
        var popup = window.OpenedPopups.LastOrDefault(item => item.PlacementTarget is { } target &&
            !target.IsAttachedToVisualTree()) ?? window.OpenedPopups.LastOrDefault();
        var surface = popup?.Child switch
        {
            ContextMenu => "ContextMenu",
            MenuFlyoutPresenter => "MenuFlyout",
            ToolTip => "ToolTip",
            _ => popup is null ? "NoPopup" : "Popup"
        };
        return $"Catalog.{catalog.LastRead}.{surface}";
    }

    public static Logger CreateFallback() => new LoggerConfiguration()
        .WriteTo.Sink(new ConsoleFallback())
        .CreateLogger();

    public static void TryEnableFiles()
    {
        try
        {
            var logDirectory = DesktopDataDirectory.File("logs");
            Directory.CreateDirectory(logDirectory);
            var fileLogger = new LoggerConfiguration()
                .Enrich.FromLogContext()
                .WriteTo.FallbackChain(
                    sink => sink.File(Path.Combine(logDirectory, "client-.log"),
                        rollingInterval: RollingInterval.Day, rollOnFileSizeLimit: true,
                        fileSizeLimitBytes: 5 * 1024 * 1024, retainedFileCountLimit: 7, shared: true),
                    sink => sink.Sink(new ConsoleFallback(), LogEventLevel.Warning))
                .WriteTo.File(new ClientDiagnosticLog(),
                    Path.Combine(logDirectory, ClientDiagnosticLog.FilePrefix + ".jsonl"),
                    rollingInterval: RollingInterval.Day, rollOnFileSizeLimit: true,
                    fileSizeLimitBytes: 2 * 1024 * 1024, retainedFileCountLimit: 7, shared: true)
                .CreateLogger();
            var fallback = Log.Logger;
            Log.Logger = fileLogger;
            (fallback as IDisposable)?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                         or NotSupportedException or System.Security.SecurityException)
        {
            Log.Logger.WriteSafeFailure(error, "OpenDesktopLogs");
        }
    }

    internal static void QueueScreenCaptureTiming(Guid captureId, string sourceKind, WindowsScreenCaptureTimingSample sample)
    {
        // A shared file sink can block while rolling or writing. Keep it off the capture worker.
        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var (id, kind, timing, windowEnd) = state;
            Log.Information(
                "Screen capture timing CaptureId={CaptureId} SourceKind={SourceKind} " +
                "WindowEndUtc={WindowEndUtc:O} WindowMs={WindowMs:0.#} " +
                "TargetFps={TargetFps} WgcArrivals={WgcArrivals} FreshFrames={FreshFrames} " +
                "CachedFrames={CachedFrames} SupersededSurfaces={SupersededSurfaces} " +
                "MissedDeadlines={MissedDeadlines} MissedBeforeReadback={MissedBeforeReadback} " +
                "MissedAfterDelay={MissedAfterDelay} MaxWakeLateMs={MaxWakeLateMs:0.##} " +
                "ReadbackMs={ReadbackMs:0.##} MaxReadbackMs={MaxReadbackMs:0.##} " +
                "MaxMapMs={MaxMapMs:0.##} MaxPixelCopyMs={MaxPixelCopyMs:0.##} " +
                "ReadbackBusy={ReadbackBusy} ReadbackQueueDrops={ReadbackQueueDrops} MaxStagingAgeMs={MaxStagingAgeMs:0.##}",
                id, kind, windowEnd, timing.WindowMs, timing.TargetFps, timing.FrameArrivals, timing.FreshFrames,
                timing.CachedFrames, timing.SupersededSurfaces, timing.MissedDeadlines, timing.MissedBeforeReadback,
                timing.MissedAfterDelay, timing.MaxWakeLateMs, timing.AverageReadbackMs, timing.MaxReadbackMs,
                timing.MaxMapMs, timing.MaxPixelCopyMs, timing.ReadbackBusy, timing.ReadbackQueueDrops,
                timing.MaxStagingAgeMs);
        }, (captureId, sourceKind, sample, DateTimeOffset.UtcNow), preferLocal: false);
    }

    public static void WriteBoundaryFailure(ClientFailureDiagnostic failure)
    {
        var level = failure.Level switch
        {
            ClientFailureLevel.Information => LogEventLevel.Information,
            ClientFailureLevel.Error => LogEventLevel.Error,
            _ => LogEventLevel.Warning
        };
        Log.Logger.WriteSafeFailure(failure.Exception, failure.Operation, level, failure.InstanceId,
            failure.ChannelId, failure.SessionId, failure.Stage, failure.StatusCode, failure.RequestId,
            failure.FailureCode, failure.DurationMilliseconds, failure.DiagnosticSourceException, failure.Count);
    }

    /// <summary>Writes only fields approved by the client diagnostic formatter.</summary>
    private sealed class ConsoleFallback : ILogEventSink
    {
        private readonly ClientDiagnosticLog _formatter = new();

        public void Emit(LogEvent logEvent) => _formatter.Format(logEvent, Console.Error);
    }
}
