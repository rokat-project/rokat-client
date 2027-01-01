namespace Rokat.Media;

/// <summary>Lets a media worker attach to subscriptions that arrived before its output graph started.</summary>
public interface IMediaSubscriptionSnapshot
{
    IReadOnlyList<IMediaSubscription> GetActiveSubscriptions();
}
