using Rokat.Client.Application.DirectMessages;

namespace Rokat.Client.Application.Connections;

/// <summary>Defines the entries of a Rokat profile transfer and limits for the stored profile snapshot.</summary>
public static class ProfileTransferFormat
{
    internal const string Header = "format.dat";
    internal static ReadOnlySpan<byte> Magic => "ROKATZIP2"u8;
    public const string Vault = "contexts.dat";
    public const string Profile = "profile.dat";
    public const int MaximumEntries = 20_000;

    internal static bool IsPortableDirectory(string path, Func<string, bool> isManaged)
    {
        if (!isManaged(path + "/")) return false;
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 1 && (segments[0].Equals(DirectMessageLocalStore.Folder, StringComparison.OrdinalIgnoreCase) ||
                                        segments[0].Equals("read-state", StringComparison.OrdinalIgnoreCase)) ||
               segments.Length == 2 && segments[0].Equals("read-state", StringComparison.OrdinalIgnoreCase) &&
               IsSha256Hex(segments[1]);
    }

    internal static bool IsPortableFile(string path, Func<string, bool> isManaged)
    {
        if (!isManaged(path)) return false;
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length switch
        {
            1 => !path.StartsWith("file-transfers-", StringComparison.OrdinalIgnoreCase) &&
                 !path.Equals("onboarding.json", StringComparison.OrdinalIgnoreCase),
            2 => segments[0].Equals(DirectMessageLocalStore.Folder, StringComparison.OrdinalIgnoreCase) &&
                 segments[1].EndsWith(".dat", StringComparison.OrdinalIgnoreCase) && HasIdPair(segments[1]),
            3 => segments[0].Equals("read-state", StringComparison.OrdinalIgnoreCase) &&
                 IsSha256Hex(segments[1]) && segments[2].EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                 HasIdPair(segments[2]),
            _ => false
        };

        static bool HasIdPair(string fileName)
        {
            var ids = Path.GetFileNameWithoutExtension(fileName).Split('-');
            return ids.Length == 2 && Guid.TryParseExact(ids[0], "N", out _) && Guid.TryParseExact(ids[1], "N", out _);
        }
    }

    private static bool IsSha256Hex(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
