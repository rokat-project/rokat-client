namespace Rokat.Client.Core.Connections;

/// <summary>Parses credential-free content references that may only be followed inside an existing client session.</summary>
public static class ContentLinkParser
{
    private const string Target = "rokat://content";

    private static readonly HashSet<string> AllowedParameters =
        ["v", "server", "channel", "forum", "message", "label", "type"];

    public static ContentLink Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 ||
            !value.StartsWith(Target + "?", StringComparison.Ordinal) || value.Contains('#') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Host != "content" || uri.AbsolutePath is not ("" or "/"))
            throw Invalid();

        var values = LinkQuery.Parse(value[(Target.Length + 1)..], AllowedParameters, Invalid, Invalid,
            rejectControlCharacters: true);

        if (values.GetValueOrDefault("v") != "1" ||
            !ClientApplicationAddressPolicy.TryParseExplicitOrigin(values.GetValueOrDefault("server"), out var server))
            throw Invalid();

        var channel = ReadId(values, "channel") ?? throw Invalid();
        var forum = ReadId(values, "forum");
        var message = ReadId(values, "message");
        var label = values.GetValueOrDefault("label");
        var type = values.GetValueOrDefault("type");
        if (type is not (null or "voice")) throw Invalid();
        var isVoiceChannel = type == "voice";
        ValidateTarget(channel, forum, message, isVoiceChannel);
        if (label is not null && !IsValidLabel(label)) throw Invalid();
        return new ContentLink(ServerContext.NormalizeAddress(server), channel, forum, message, label, isVoiceChannel);
    }

    public static string Build(ContentLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(link.ServerAddress)) throw Invalid();
        ValidateTarget(link.ChannelId, link.ForumId, link.MessageId, link.IsVoiceChannel);
        var server = ServerContext.NormalizeAddress(link.ServerAddress);
        var result = $"{Target}?v=1&server={Uri.EscapeDataString(server.AbsoluteUri)}&channel={link.ChannelId:D}";
        if (link.ForumId is { } forum) result += $"&forum={forum:D}";
        if (link.MessageId is { } message) result += $"&message={message:D}";
        if (link.IsVoiceChannel) result += "&type=voice";
        if (link.Label is { } label && IsValidLabel(label)) result += $"&label={Uri.EscapeDataString(label)}";
        return result;
    }

    public static bool TryParse(string? value, out ContentLink? link)
    {
        link = null;
        if (value is null) return false;
        try
        {
            link = Parse(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static Guid? ReadId(Dictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out var text)) return null;
        return Guid.TryParseExact(text, "D", out var id) ? id : throw Invalid();
    }

    private static void ValidateTarget(Guid channel, Guid? forum, Guid? message, bool isVoiceChannel)
    {
        if (channel == Guid.Empty || forum == Guid.Empty || message == Guid.Empty || forum == channel ||
            (isVoiceChannel && (forum.HasValue || message.HasValue)))
            throw Invalid();
    }

    private static bool IsValidLabel(string label)
    {
        return !string.IsNullOrWhiteSpace(label) && label.Length <= 256 && !label.Any(char.IsControl);
    }

    private static FormatException Invalid()
    {
        return new FormatException("Некорректная внутренняя ссылка Rokat.");
    }
}
