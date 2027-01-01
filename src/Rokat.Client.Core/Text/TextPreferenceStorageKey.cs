using System.Security.Cryptography;
using System.Text;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Core.Text;

/// <summary>Builds the shared storage identity for text preferences isolated by server address, instance and profile.</summary>
internal static class TextPreferenceStorageKey
{
    public static string Create(TextContextKey context, Uri? serverAddress)
    {
        var server = serverAddress is null
            ? "local"
            : Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(ServerContext.NormalizeAddress(serverAddress).AbsoluteUri)));
        return $"{server}/{context.InstanceId:D}/{context.ProfileId:D}";
    }

    public static bool MatchesInstance(string key, Guid instanceId)
    {
        var parts = key.Split('/');
        return parts.Length >= 3 && Guid.TryParseExact(parts[1], "D", out var id) && id == instanceId;
    }
}
