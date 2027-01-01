using System.Collections.Frozen;

namespace Rokat.GameActivity.Catalog;

/// <summary>Indexes executable basenames once and checks only their path suffixes without allocating during lookup.</summary>
public sealed class GameCatalog
{
    private readonly FrozenDictionary<string, Rule[]> _executables;
    public int GameCount { get; }
    public int RuleCount { get; }

    internal bool ContainsExecutable(string executableName) => _executables.ContainsKey(executableName);

    public GameCatalog(IEnumerable<ManualGameMapping> games)
    {
        var index = new Dictionary<string, List<Rule>>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in games)
        {
            var identity = game with { ExecutableNames = [] };
            foreach (var raw in game.ExecutableNames)
            {
                if (string.IsNullOrWhiteSpace(raw) || raw.Length > 512) continue;
                var path = raw.Trim().Replace('\\', '/');
                if (path.StartsWith('>'))
                {
                    path = path[1..];
                    if (path.Contains('/')) continue;
                }

                if (path.Length == 0 || path.StartsWith('/') || path.Contains(':') ||
                    HasInvalidPathSegment(path) ||
                    path.Any(x => char.IsControl(x) || x is '*' or '?' or '"' or '<' or '>')) continue;
                var basename = path[(path.LastIndexOf('/') + 1)..];
                if (!index.TryGetValue(basename, out var rules)) index[basename] = rules = [];
                rules.Add(new Rule(identity, path));
                ids.Add(game.Id);
                RuleCount++;
            }
        }

        GameCount = ids.Count;
        _executables = index.ToFrozenDictionary(x => x.Key,
            x => x.Value.OrderByDescending(rule => rule.Path.Length)
                .ThenBy(rule => rule.Game.Id, StringComparer.Ordinal).ToArray(),
            StringComparer.OrdinalIgnoreCase);
    }

    public ManualGameMapping? FindForProcess(GameProcessSnapshot process)
    {
        if (!_executables.TryGetValue(process.ExecutableName, out var rules)) return null;
        foreach (var rule in rules)
            if (!rule.Path.Contains('/') || (process.ExecutablePath is { } path && MatchesSuffix(path, rule.Path)))
                return rule.Game;

        return null;
    }

    private static bool HasInvalidPathSegment(string path)
    {
        ReadOnlySpan<char> remaining = path;
        while (true)
        {
            var separator = remaining.IndexOf('/');
            var segment = separator < 0 ? remaining : remaining[..separator];
            if (segment.IsEmpty || segment is "." || segment is "..") return true;
            if (separator < 0) return false;
            remaining = remaining[(separator + 1)..];
        }
    }

    private static bool MatchesSuffix(string path, string suffix)
    {
        var offset = path.Length - suffix.Length;
        if (offset < 0 || (offset > 0 && path[offset - 1] is not ('/' or '\\'))) return false;
        for (var i = 0; i < suffix.Length; i++)
        {
            var actual = path[offset + i];
            var expected = suffix[i];
            if (actual != expected && !(actual == '\\' && expected == '/') &&
                char.ToUpperInvariant(actual) != char.ToUpperInvariant(expected)) return false;
        }

        return true;
    }

    private readonly record struct Rule(ManualGameMapping Game, string Path);
}
