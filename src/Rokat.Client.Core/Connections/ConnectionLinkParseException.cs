namespace Rokat.Client.Core.Connections;

/// <summary>Локальная ошибка формата ссылки подключения.</summary>
public sealed class ConnectionLinkParseException(string message, bool invalidAddress = false) : FormatException(message)
{
    public bool InvalidAddress { get; } = invalidAddress;
}
