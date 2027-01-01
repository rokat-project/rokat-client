namespace Rokat.Client.Core.Text;

/// <summary>Bounds materialized text history independently of retained server history and image caches.</summary>
public sealed record TextHistoryCacheOptions
{
    public int MessagesPerChannel { get; init; } = 2_000;
    public int TotalMessages { get; init; } = 20_000;
}
