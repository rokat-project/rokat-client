namespace Rokat.GameActivity.Catalog;

/// <summary>Validates a user-edited game name and its optional Steam launch target.</summary>
public sealed record ManualGameDefinition
{
    public ManualGameDefinition(string name, string? launchUri)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 128)
            throw new ArgumentException("A game name must contain between one and 128 characters.", nameof(name));
        var launch = string.IsNullOrWhiteSpace(launchUri) ? null : launchUri.Trim();
        if (launch is not null && (!Uri.TryCreate(launch, UriKind.Absolute, out var uri) ||
                                   uri.Scheme != "steam" || uri.Host != "rungameid" ||
                                   !string.IsNullOrEmpty(uri.Query) ||
                                   !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo) ||
                                   uri.AbsolutePath.Length <= 1 || !uri.AbsolutePath[1..].All(char.IsAsciiDigit) ||
                                   !long.TryParse(uri.AbsolutePath[1..], out var id) || id <= 0))
            throw new ArgumentException("The Steam launch target is invalid.", nameof(launchUri));
        Name = name.Trim();
        LaunchUri = launch;
    }

    public string Name { get; }
    public string? LaunchUri { get; }
}
