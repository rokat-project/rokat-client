using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Exposes shared inertial scrolling events to conversation anchoring and history paging.</summary>
public sealed class ChatScrollViewer : ScrollViewer
{
    private readonly InertialScrolling.ScrollState _scroll;

    public bool IsWheelScrolling => _scroll.IsWheelScrolling;

    public event Action<bool>? WheelStarted
    {
        add => _scroll.WheelStarted += value;
        remove => _scroll.WheelStarted -= value;
    }

    public event Action<bool>? WheelFinished
    {
        add => _scroll.WheelFinished += value;
        remove => _scroll.WheelFinished -= value;
    }

    public event Action<double>? WheelStep
    {
        add => _scroll.WheelStep += value;
        remove => _scroll.WheelStep -= value;
    }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public ChatScrollViewer()
    {
        InertialScrolling.SetIsEnabled(this, true);
        _scroll = InertialScrolling.State(this);
    }

    public void StopScrolling()
    {
        _scroll.StopScrolling();
    }
}
