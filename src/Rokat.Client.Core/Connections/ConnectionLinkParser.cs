namespace Rokat.Client.Core.Connections;

/// <summary>Разбирает ссылки подключения и проверяет публичный адрес перед выдачей приглашения.</summary>
public sealed class ConnectionLinkParser : IConnectionLinkService
{
    private static readonly HashSet<string> AllowedParameters =
        ["v", "server", "name", "ref"];

    /// <summary>Accepts an address or invitation in user input. System URI activation still requires a v1 link.</summary>
    public ConnectionLink ParseInput(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw Invalid("Введите ссылку или адрес сервера.");
        value = value.Trim();
        if (value.StartsWith(ProtocolConstants.LinkScheme + ":", StringComparison.OrdinalIgnoreCase))
            return Parse(value);
        if (!ClientApplicationAddressPolicy.TryParseOrigin(value, out var address)) throw InvalidAddress();
        return new ConnectionLink(ServerContext.NormalizeAddress(address), null);
    }

    public ConnectionLink Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw Invalid("Некорректная ссылка подключения.");

        var outerTarget = value.Split(['?', '#'], 2)[0];
        if (!string.Equals(outerTarget, $"{ProtocolConstants.LinkScheme}://{ProtocolConstants.LinkHost}",
                StringComparison.Ordinal) ||
            !string.Equals(uri.Scheme, ProtocolConstants.LinkScheme, StringComparison.Ordinal) ||
            !string.Equals(uri.Host, ProtocolConstants.LinkHost, StringComparison.Ordinal) ||
            uri.UserInfo.Length != 0 || !string.IsNullOrEmpty(uri.Fragment))
            throw Invalid("Некорректная ссылка подключения.");

        var queryStart = value.IndexOf('?');
        var rawQuery = queryStart < 0 ? string.Empty : value[(queryStart + 1)..].Split('#', 2)[0];
        var values = LinkQuery.Parse(rawQuery, AllowedParameters,
            () => Invalid("Некорректные параметры ссылки."),
            () => Invalid("Некорректное percent-кодирование."), rejectControlCharacters: true);
        if (!values.TryGetValue("v", out var version) || version != ProtocolConstants.LinkVersion.ToString() ||
            !values.TryGetValue("server", out var serverValue))
            throw Invalid("Некорректная ссылка подключения.");

        if (!ClientApplicationAddressPolicy.TryParseExplicitOrigin(serverValue, out var server))
            throw InvalidAddress();

        var normalized = ServerContext.NormalizeAddress(server);
        values.TryGetValue("name", out var name);
        if (name is { Length: 0 or > 128 }) throw Invalid("Некорректное имя сервера.");

        values.TryGetValue("ref", out var reference);
        ValidateReference(reference);
        return new ConnectionLink(normalized, name, reference);
    }

    /// <summary>Rechecks the saved host before sharing a public invitation outside the application.</summary>
    public static async Task<string> BuildForSharingAsync(Uri address, CancellationToken token = default)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address) ||
            !await ClientApplicationAddressPolicy.IsSupportedHostAsync(address, token).ConfigureAwait(false))
            throw Invalid("Для подключения нужен IP-адрес или домен с публичным адресом.");
        return new ConnectionLinkParser().Build(new ConnectionLink(address, null));
    }

    public string Build(ConnectionLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(link.ServerAddress))
            throw Invalid("Некорректный адрес сервера.");

        var server = ServerContext.NormalizeAddress(link.ServerAddress);
        if (link.DisplayName is { Length: 0 or > 128 } || link.DisplayName?.Any(char.IsControl) == true)
            throw Invalid("Некорректное имя сервера.");

        var result =
            $"{ProtocolConstants.LinkScheme}://{ProtocolConstants.LinkHost}?v={ProtocolConstants.LinkVersion}&server={Uri.EscapeDataString(server.ToString())}";
        if (link.DisplayName is not null) result += $"&name={Uri.EscapeDataString(link.DisplayName)}";
        ValidateReference(link.ReferenceCode);
        if (link.ReferenceCode is not null) result += $"&ref={Uri.EscapeDataString(link.ReferenceCode)}";
        return result;
    }

    /// <summary>Checks the optional named-invitation code used for first-login attribution.</summary>
    public static bool IsValidReference(string? code) => code is null || code.Length == 32 &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static void ValidateReference(string? code)
    {
        if (!IsValidReference(code))
            throw Invalid("Некорректный код ссылки подключения.");
    }

    private static ConnectionLinkParseException Invalid(string message)
    {
        return new ConnectionLinkParseException(message);
    }

    private static ConnectionLinkParseException InvalidAddress() =>
        new("Для подключения нужен IP-адрес или домен с публичным адресом.", invalidAddress: true);
}
