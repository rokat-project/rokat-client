using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Activity;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Reports app-wide activity once per minute for every connected server, independently of chat selection.</summary>
public sealed partial class MainWindowViewModel
{
    private DesktopActivityMonitor? _activityMonitor;
    private Task? _activityLoop;

    private void StartActivityReporting()
    {
        _activityMonitor = new DesktopActivityMonitor(ClientActivityTracker.Shared);
        var lifetime = _lifetime.Token;
        _activityLoop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime).ConfigureAwait(false))
                {
                    var (chats, voice) = await Dispatcher.UIThread.InvokeAsync(
                        () => (_chats.Values.ToArray(), Voice?.CurrentVoiceSession), DispatcherPriority.Background,
                        lifetime);
                    foreach (var chat in chats)
                        try
                        {
                            var sameServer = voice is not null && voice.Server ==
                                new ServerContextKey(chat.ContextKey.InstanceId, chat.ServerAddress);
                            var state = await chat.ReportActivityAsync(sameServer ? voice!.SessionId : null, lifetime)
                                .ConfigureAwait(false);
                            if (state is not null)
                                _presenceTimeouts
                                        [new ServerContextKey(chat.ContextKey.InstanceId, chat.ServerAddress)] =
                                    state.Settings.TimeoutMinutes;
                            if (sameServer && state is not null && Voice is { } owner)
                                await owner.ApplyAfkStateAsync(voice!.Server, voice.SessionId, state, lifetime)
                                    .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception exception)
                        {
                            _logger.WriteSafeFailure(exception, "AfkActivityReport");
                        }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }, CancellationToken.None);
    }
}
