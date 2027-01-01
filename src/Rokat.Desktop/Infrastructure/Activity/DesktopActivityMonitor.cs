using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Client.Core.Connections;
using Rokat.Platform.Windows.Input;

namespace Rokat.Desktop.Infrastructure.Activity;

/// <summary>Observes handled input across all Rokat windows and popups without tracking other applications.</summary>
internal sealed class DesktopActivityMonitor : IDisposable
{
    private readonly IDisposable[] _handlers;

    public DesktopActivityMonitor(ClientActivityTracker tracker)
    {
        tracker.SetSystemActivitySource(new WindowsSystemActivitySource());

        _handlers =
        [
            Observe(InputElement.PointerMovedEvent), Observe(InputElement.PointerPressedEvent),
            Observe(InputElement.PointerReleasedEvent), Observe(InputElement.PointerWheelChangedEvent),
            Observe(InputElement.KeyDownEvent), Observe(InputElement.KeyUpEvent), Observe(InputElement.TextInputEvent)
        ];
        return;

        IDisposable Observe(RoutedEvent routedEvent)
        {
            return routedEvent.AddClassHandler(typeof(TopLevel),
                (_, _) => tracker.RecordInteraction(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
                true);
        }
    }

    public void Dispose()
    {
        foreach (var handler in _handlers) handler.Dispose();
    }
}
