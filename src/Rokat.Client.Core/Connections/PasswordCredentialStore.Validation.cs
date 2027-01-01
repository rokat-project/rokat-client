using System.Security.Cryptography;

namespace Rokat.Client.Core.Connections;

public sealed partial class PasswordCredentialStore
{
    private static void ValidateContexts(IReadOnlyList<StoredServerContext> contexts, bool requireLocal)
    {
        var instances = new HashSet<Guid>();
        var addresses = new HashSet<Uri>();
        foreach (var context in contexts)
        {
            if (context is null || context.ServerAddress is null || context.InstanceId == Guid.Empty ||
                !instances.Add(context.InstanceId) || (!context.Hidden && !addresses.Add(context.ServerAddress)) ||
                string.IsNullOrWhiteSpace(context.DisplayName) || context.DisplayName.Length > 128 ||
                context.ServerName is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 512) ||
                !ConnectionLinkParser.IsValidReference(context.FirstConnectionLinkCode) ||
                !ConnectionLinkParser.IsValidReference(context.PendingConnectionLinkCode))
                throw new InvalidDataException("Invalid or duplicate saved server.");

            _ = ServerTrustPin.Create(context.ServerAddress, context.InstanceId, context.ServerIdentityKey);
            var bookmark = IsPortableBookmark(context);
            if (!bookmark && (context.UserId == Guid.Empty || string.IsNullOrWhiteSpace(context.ProfileSecret) ||
                              context.PendingConnectionLinkCode is not null) ||
                bookmark && (context.ProfileSecret is not null || context.FirstConnectionLinkCode is not null ||
                             context.Session is not null))
                throw new InvalidDataException("Invalid saved profile credentials.");

            if (requireLocal)
            {
                ValidateProfileIdentity(context.ProfileIdentityKey);
                if (context.DeviceId == Guid.Empty || !IsDeviceSecret(context.DeviceSecret))
                    throw new InvalidDataException("Invalid saved device credentials.");
            }
            else
            {
                if (context.DeviceId != Guid.Empty || context.DeviceSecret is not null || context.Session is not null ||
                    context.AutoConnect || context.Hidden ||
                    bookmark && context.ProfileIdentityKey is not null)
                    throw new InvalidDataException("Invalid portable profile credentials.");
                if (!bookmark) ValidateProfileIdentity(context.ProfileIdentityKey);
            }

            if (context.Session is { } session && (string.IsNullOrWhiteSpace(session.SessionToken) ||
                session.UserId != context.UserId || session.SessionId == Guid.Empty || session.PasswordVersion < 0))
                throw new InvalidDataException("Invalid saved session.");
        }
    }

    private static bool IsDeviceSecret(string? secret)
    {
        if (secret is null || secret.Length != 44) return false;
        byte[]? bytes = null;
        try
        {
            bytes = Convert.FromBase64String(secret);
            return bytes.Length == 32 && Convert.ToBase64String(bytes) == secret;
        }
        catch (FormatException) { return false; }
        finally { Clear(bytes); }
    }
}
