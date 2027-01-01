using System.Text.RegularExpressions;
using Microsoft.Win32;
using Rokat.GameActivity;
using Rokat.GameActivity.Catalog;

namespace Rokat.Platform.Windows.GameActivity;

/// <summary>Offers a Steam launch URI only when the local Steam library contains the corresponding installed game.</summary>
public static partial class WindowsGameLaunchResolver
{
    public static Task<string?> ResolveLaunchUriAsync(ManualGameMapping game, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!ManualGameMappings.IsSafeLaunchUri(game.LaunchUri) ||
                !Uri.TryCreate(game.LaunchUri, UriKind.Absolute, out var uri) || uri.Scheme != "steam") return null;
            if (!long.TryParse(uri.AbsolutePath.Trim('/'), out var appId) || appId <= 0) return null;
            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string steamPath && Directory.Exists(steamPath)) libraries.Add(steamPath);
            foreach (var root in libraries.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var config = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                try
                {
                    if (!File.Exists(config) || new FileInfo(config).Length > 1024 * 1024) continue;
                    foreach (Match match in LibraryPathRegex().Matches(File.ReadAllText(config)))
                    {
                        var path = match.Groups[1].Value.Replace(@"\\", @"\", StringComparison.Ordinal);
                        if (Path.IsPathFullyQualified(path)) libraries.Add(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach (var library in libraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf"))) return game.LaunchUri;
            }

            return null;
        }, cancellationToken);
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LibraryPathRegex();
}
