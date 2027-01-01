using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.SingleInstance;

/// <summary>Validates activation text and keeps malformed links out of the network layer.</summary>
public sealed class ConnectionLinkActivation(IConnectionLinkService linkService)
{
    private const string LinkPrefix = "rokat://connect?";
    private const string WindowsLinkPrefix = "rokat://connect/?";

    public bool TryParse(string? value, out ConnectionLink? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            var parseValue = value.Trim();
            // Windows URI activation inserts the root slash after the authority.
            // Remove only that literal slash; leave the raw query for the strict parser.
            if (parseValue.StartsWith(WindowsLinkPrefix, StringComparison.Ordinal))
                parseValue = LinkPrefix + parseValue[WindowsLinkPrefix.Length..];
            link = linkService.Parse(parseValue);
            return true;
        }
        catch (ConnectionLinkParseException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string? FindCommandLineLink(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.FirstOrDefault(static value => value.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase) ||
                                                   value.StartsWith(WindowsLinkPrefix,
                                                       StringComparison.OrdinalIgnoreCase));
    }
}
