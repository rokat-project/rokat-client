namespace Rokat.Client.Core.Text;

/// <summary>Invalidates pending notification deliveries when their server or private channel is revoked.</summary>
public sealed class TextNotificationDeliveryGuard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TextContextKey, long> _contexts = new();
    private readonly Dictionary<(TextContextKey Context, Guid Channel), long> _channels = new();

    public TextNotificationDeliveryTicket Capture(TextContextKey context, Guid channel)
    {
        lock (_gate)
        {
            return new TextNotificationDeliveryTicket(context, channel, _contexts.GetValueOrDefault(context),
                _channels.GetValueOrDefault((context, channel)));
        }
    }

    public bool IsCurrent(TextNotificationDeliveryTicket ticket)
    {
        lock (_gate)
        {
            return _contexts.GetValueOrDefault(ticket.Context) == ticket.ContextGeneration &&
                   _channels.GetValueOrDefault((ticket.Context, ticket.Channel)) == ticket.ChannelGeneration;
        }
    }

    public void Cancel(TextContextKey context, Guid? channel = null)
    {
        lock (_gate)
        {
            if (channel is { } scope) _channels[(context, scope)] = _channels.GetValueOrDefault((context, scope)) + 1;
            else _contexts[context] = _contexts.GetValueOrDefault(context) + 1;
        }
    }
}

public sealed record TextNotificationDeliveryTicket(
    TextContextKey Context,
    Guid Channel,
    long ContextGeneration,
    long ChannelGeneration);
