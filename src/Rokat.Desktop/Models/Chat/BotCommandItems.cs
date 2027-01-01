using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Displays a simple command using its installation namespace and stable key.</summary>
public sealed class BotCommandChoice(BotCommandCatalogEntryDto source)
{
    public BotCommandCatalogEntryDto Source { get; } = source;
    public string Route => "/" + Source.CommandNamespace + " " + Source.Command.Key;
    public string DisplayName => Source.DisplayName;
    public string Description => Source.Command.Description;
    public string Usage => Source.Command.Usage ?? "";
    public bool HasUsage => !string.IsNullOrWhiteSpace(Usage);
    public bool IsOnline => Source.Online;

    public Localization.TextValue OnlineStatus =>
        Localization.TextValue.Resource(Source.Online ? "UiOnline" : "UiOffline");
}

public sealed record BotSelectChoice(string Name, string Value)
{
    public override string ToString()
    {
        return Name;
    }
}

/// <summary>Keeps explicit command text without querying a bot while the user types.</summary>
public sealed partial class BotCommandInput : ObservableObject
{
    [ObservableProperty] public partial string Value { get; set; } = "";
}
