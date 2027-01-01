namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Remembers successful file selections for the current application session.</summary>
internal static class RecentFileDirectories
{
    private static string? _chat;
    private static string? _catalog;

    internal static string? Chat => _chat;
    internal static string? Catalog => _catalog;

    internal static void RememberChat(IEnumerable<string> paths) => Remember(paths, ref _chat);
    internal static void RememberCatalog(IEnumerable<string> paths) => Remember(paths, ref _catalog);

    private static void Remember(IEnumerable<string> paths, ref string? directory)
    {
        var first = paths.FirstOrDefault();
        if (first is null) return;
        if (Path.GetDirectoryName(first) is { Length: > 0 } parent) directory = parent;
    }
}
