using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Provides the versioned vodozemac Olm v1 cryptographic operations for direct messages.</summary>
public static partial class DirectMessageCrypto
{
    private const string Protocol = "olm-v1";

    /// <summary>Creates a new local identity and an initial set of published one-time keys.</summary>
    public static DirectMessageCryptoResult<DirectMessageAccountBundle> CreateAccount(int oneTimeKeyCount = 32) =>
        Process<DirectMessageAccountBundle>(new CreateAccountRequest(Protocol, oneTimeKeyCount));

    /// <summary>Creates new one-time keys while retaining the identity and previously used key history.</summary>
    public static DirectMessageCryptoResult<DirectMessageAccountBundle> ReplenishKeys(
        string accountState,
        int oneTimeKeyCount = 32) =>
        Process<DirectMessageAccountBundle>(new ReplenishKeysRequest(Protocol, accountState, oneTimeKeyCount));

    /// <summary>Replaces published prekeys while retaining the long-term identity and existing conversation sessions.</summary>
    public static DirectMessageCryptoResult<DirectMessageAccountBundle> ResetPreKeys(
        string accountState,
        int oneTimeKeyCount = 32) =>
        Process<DirectMessageAccountBundle>(new ResetPreKeysRequest(Protocol, accountState, oneTimeKeyCount));

    /// <summary>Establishes an Olm session and encrypts the first message for a verified server-published key bundle.</summary>
    public static DirectMessageCryptoResult<EncryptedDirectMessage> CreateOutboundSession(
        string accountState,
        DirectMessagePublicIdentity recipientIdentity,
        DirectMessagePreKey recipientPreKey,
        bool isFallback,
        string plaintext) =>
        Process<EncryptedDirectMessage>(new CreateOutboundSessionRequest(Protocol, accountState, recipientIdentity, recipientPreKey, isFallback, plaintext));

    /// <summary>Creates an inbound session from a first message and returns its authenticated plaintext.</summary>
    public static DirectMessageCryptoResult<DecryptedDirectMessage> CreateInboundSession(
        string accountState,
        string senderIdentityKey,
        string ciphertext) =>
        Process<DecryptedDirectMessage>(new CreateInboundSessionRequest(Protocol, accountState, senderIdentityKey, ciphertext));

    /// <summary>Encrypts a later message using a previously persisted session state.</summary>
    public static DirectMessageCryptoResult<EncryptedDirectMessage> Encrypt(
        string sessionState,
        string plaintext) =>
        Process<EncryptedDirectMessage>(new EncryptRequest(Protocol, sessionState, plaintext));

    /// <summary>Decrypts a later Olm message and returns the updated session state.</summary>
    public static DirectMessageCryptoResult<DecryptedDirectMessage> Decrypt(
        string sessionState,
        int messageType,
        string ciphertext) =>
        Process<DecryptedDirectMessage>(new DecryptRequest(Protocol, sessionState, messageType, ciphertext));

    private static DirectMessageCryptoResult<T> Process<T>(DirectMessageCryptoRequest request)
        where T : class
    {
        var requestTypeInfo = DirectMessageCryptoJsonContext.Default.GetTypeInfo(request.GetType())
            ?? throw new DirectMessageCryptoException("The direct-message crypto request type is not registered.");
        var input = JsonSerializer.SerializeToUtf8Bytes(request, requestTypeInfo);
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        try
        {
            Marshal.Copy(input, 0, inputPointer, input.Length);
            var status = ProcessJson(inputPointer, (nuint)input.Length, out var responsePointer, out var responseLength);
            if (status != 0 || responsePointer == 0 || responseLength > int.MaxValue)
            {
                if (responsePointer != 0)
                {
                    Free(responsePointer);
                }

                throw new DirectMessageCryptoException("The native direct-message crypto operation failed.");
            }

            try
            {
                var responseBytes = ReadNativeResponse(responsePointer, (int)responseLength);
                DirectMessageCryptoResponse response;
                try
                {
                    response = JsonSerializer.Deserialize(responseBytes,
                        DirectMessageCryptoJsonContext.Default.DirectMessageCryptoResponse)
                        ?? throw new DirectMessageCryptoException("The native direct-message crypto response was empty.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(responseBytes);
                }

                if (!response.Success)
                {
                    return new DirectMessageCryptoResult<T>(null, response.ErrorCode ?? "crypto_error");
                }

                var responseTypeInfo = DirectMessageCryptoJsonContext.Default.GetTypeInfo(typeof(T))
                    ?? throw new DirectMessageCryptoException("The direct-message crypto response type is not registered.");
                return response.Payload.Deserialize(responseTypeInfo) is not T value
                    ? throw new DirectMessageCryptoException("The native direct-message crypto response has an unexpected payload.")
                    : new DirectMessageCryptoResult<T>(value, null);
            }
            catch (JsonException exception)
            {
                throw new DirectMessageCryptoException("The native direct-message crypto response could not be decoded.", exception);
            }
            finally
            {
                Free(responsePointer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPointer);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static byte[] ReadNativeResponse(nint responsePointer, int responseLength)
    {
        var response = new byte[responseLength];
        Marshal.Copy(responsePointer, response, 0, response.Length);
        return response;
    }

    [LibraryImport("rokat_direct_message_crypto", EntryPoint = "rdm_process_json")]
    private static partial int ProcessJson(nint input, nuint inputLength, out nint output, out nuint outputLength);

    [LibraryImport("rokat_direct_message_crypto", EntryPoint = "rdm_free")]
    private static partial void Free(nint memory);
}

/// <summary>Contains the verified public identity and signed prekeys advertised to a server.</summary>
public sealed record DirectMessageAccountBundle(
    DirectMessagePublicIdentity Identity,
    DirectMessagePreKey FallbackKey,
    IReadOnlyList<DirectMessagePreKey> OneTimeKeys,
    string AccountState);

/// <summary>Contains an Olm ciphertext, its message type, session identifier, and updated ratchet state.</summary>
public sealed record EncryptedDirectMessage(int MessageType, string Ciphertext, string SessionId, string SessionState, string? AccountState);

/// <summary>Contains authenticated Olm plaintext and the updated account or session state.</summary>
public sealed record DecryptedDirectMessage(string Plaintext, string SessionId, string? AccountState, string? SessionState);

/// <summary>Represents a successful crypto result or a stable native error code.</summary>
public sealed record DirectMessageCryptoResult<T>(T? Value, string? ErrorCode);

/// <summary>Reports invalid native responses or failures loading the required crypto library.</summary>
public sealed class DirectMessageCryptoException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal abstract record DirectMessageCryptoRequest(string Protocol, string Operation);
internal sealed record CreateAccountRequest(string Protocol, int OneTimeKeyCount) : DirectMessageCryptoRequest(Protocol, "createAccount");
internal sealed record ReplenishKeysRequest(string Protocol, string AccountState, int OneTimeKeyCount) : DirectMessageCryptoRequest(Protocol, "replenishKeys");
internal sealed record ResetPreKeysRequest(string Protocol, string AccountState, int OneTimeKeyCount) : DirectMessageCryptoRequest(Protocol, "resetPreKeys");
internal sealed record CreateOutboundSessionRequest(string Protocol, string AccountState, DirectMessagePublicIdentity RecipientIdentity, DirectMessagePreKey RecipientPreKey, bool IsFallback, string Plaintext) : DirectMessageCryptoRequest(Protocol, "createOutboundSession");
internal sealed record CreateInboundSessionRequest(string Protocol, string AccountState, string SenderIdentityKey, string Ciphertext) : DirectMessageCryptoRequest(Protocol, "createInboundSession");
internal sealed record EncryptRequest(string Protocol, string SessionState, string Plaintext) : DirectMessageCryptoRequest(Protocol, "encrypt");
internal sealed record DecryptRequest(string Protocol, string SessionState, int MessageType, string Ciphertext) : DirectMessageCryptoRequest(Protocol, "decrypt");
internal sealed record DirectMessageCryptoResponse(bool Success, string? ErrorCode, JsonElement Payload);
