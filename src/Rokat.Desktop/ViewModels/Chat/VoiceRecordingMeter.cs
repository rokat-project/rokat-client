using Avalonia.Threading;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Samples the active recording and smooths the level displayed by the composer.</summary>
internal static class VoiceRecordingMeter
{
    public static double Smooth(double previous, double level)
    {
        var factor = level >= previous ? 0.75 : 0.25;
        var smoothed = previous + (level - previous) * factor;
        return smoothed < 0.1 ? 0 : smoothed;
    }

    public static async Task RunAsync(VoiceMessageRecorder recorder, Func<bool> isCurrent,
        Action<double> setLevel, Action updateTime, CancellationToken cancellationToken)
    {
        var shownSecond = -1;
        double displayed = 0;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var level = Math.Clamp(recorder.Level * 100, 0, 100);
                var second = (int)recorder.Elapsed.TotalSeconds;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || !isCurrent()) return;
                    displayed = Smooth(displayed, level);
                    setLevel(displayed);
                    if (shownSecond == second) return;
                    shownSecond = second;
                    updateTime();
                }, DispatcherPriority.Background, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
