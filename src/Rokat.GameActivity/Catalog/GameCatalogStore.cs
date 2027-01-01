using System.IO.Compression;
using System.Text.Json;

namespace Rokat.GameActivity.Catalog;

/// <summary>Loads game detection rules and individual thumbnails solely from the installed client.</summary>
public sealed class GameCatalogStore
{
    public async Task<GameCatalog> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var resource = Resource("detectable.json.gz");
        await using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        await using var bounded = new BoundedCatalogStream(gzip, CatalogEntry.MaximumBytes);
        var games = new List<ManualGameMapping>();
        var rules = 0;
        await foreach (var game in JsonSerializer
                           .DeserializeAsyncEnumerable(bounded, GameActivityJsonContext.Default.CatalogEntry,
                               cancellationToken).ConfigureAwait(false))
        {
            if (game is null || !CatalogEntry.ValidIdentity(game.Id, game.Name) ||
                game.ExecutableNames is not { Length: > 0 } ||
                game.ExecutableNames.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 512))
                throw new InvalidDataException("Invalid bundled game catalog.");
            rules += game.ExecutableNames.Length;
            if (games.Count >= CatalogEntry.MaximumEntries || rules > CatalogEntry.MaximumRules)
                throw new InvalidDataException("Bundled game catalog exceeds its limits.");
            games.Add(new ManualGameMapping(game.Id, game.Name, game.ExecutableNames)
            {
                OverlayEnabledByDefault = game.OverlayEnabledByDefault
            });
        }

        var catalog = new GameCatalog(games);
        if (catalog.RuleCount == 0) throw new InvalidDataException("Empty bundled game catalog.");
        return catalog;
    }

    /// <summary>Returns the requested WebP as an independent, caller-owned stream, or null for an unknown game.</summary>
    public static Stream? OpenIcon(string? gameId)
    {
        if (!GameIconArchive.TryParseId(gameId, out var id)) return null;
        using var stream = typeof(GameCatalogStore).Assembly.GetManifestResourceStream("Rokat.GameActivity.game-icons.bin");
        if (stream is null) return null;
        try
        {
            return GameIconArchive.Open(stream, id);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static Stream Resource(string name) =>
        typeof(GameCatalogStore).Assembly.GetManifestResourceStream("Rokat.GameActivity." + name)
        ?? throw new InvalidOperationException("Bundled game catalog is missing.");
}
