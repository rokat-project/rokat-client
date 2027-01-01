using Rokat.Contracts;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Displays a webhook's fixed destination and automation identity without retaining its sending credential.</summary>
public sealed record IncomingWebhookItem(IncomingWebhookDto Source, string ChannelName)
{
    public Guid Id => Source.Id;
    public string Name => Source.Name;
    public TextValue State => TextValue.Resource(Source.Enabled ? "UiEnabled" : "UiDisabled");

    public override string ToString()
    {
        return Name + " · " + ChannelName;
    }
}
