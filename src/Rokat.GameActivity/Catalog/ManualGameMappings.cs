using System.Collections.Frozen;

namespace Rokat.GameActivity.Catalog;

/// <summary>Atomically indexes explicit local overrides, which take precedence over the bundled game catalog.</summary>
public sealed class ManualGameMappings
{
    private Snapshot _snapshot = new([], FrozenDictionary<string, ManualGameMapping>.Empty);

    public IReadOnlyList<ManualGameMapping> Entries => Volatile.Read(ref _snapshot).Entries;

    internal bool ContainsExecutable(string executableName) =>
        Volatile.Read(ref _snapshot).ByExecutable.ContainsKey(executableName);

    public void Replace(IEnumerable<ManualGameMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        var normalized = mappings.Take(512)
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
            .Select(x =>
            {
                var id = x.Id.Trim();
                var name = x.Name.Trim();
                return new ManualGameMapping(
                    id[..Math.Min(id.Length, 128)],
                    name[..Math.Min(name.Length, 128)],
                    Array.AsReadOnly([.. x.ExecutableNames.Where(n => !string.IsNullOrWhiteSpace(n))
                        .Select(n => Path.GetFileName(n).ToLowerInvariant()).Distinct().Take(16)]),
                    IsSafeLaunchUri(x.LaunchUri) ? x.LaunchUri : null);
            }).ToArray();
        var index = new Dictionary<string, ManualGameMapping>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in normalized)
            foreach (var name in game.ExecutableNames)
                index.TryAdd(name, game);
        Volatile.Write(ref _snapshot,
            new Snapshot(Array.AsReadOnly(normalized), index.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)));
    }

    public ManualGameMapping? FindById(string id)
    {
        return Entries.FirstOrDefault(x => x.Id == id);
    }

    public ManualGameMapping? FindForProcess(GameProcessSnapshot process)
    {
        return Volatile.Read(ref _snapshot).ByExecutable.GetValueOrDefault(process.ExecutableName);
    }

    private sealed record Snapshot(
        IReadOnlyList<ManualGameMapping> Entries,
        FrozenDictionary<string, ManualGameMapping> ByExecutable);

    public static bool IsSafeLaunchUri(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               uri.Scheme.Equals("steam",
                   StringComparison.OrdinalIgnoreCase) &&
               uri.Host.Equals("rungameid",
                   StringComparison.OrdinalIgnoreCase) &&
               string.IsNullOrEmpty(uri.UserInfo) &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment) &&
               long.TryParse(uri.AbsolutePath.Trim('/'), out var id) &&
               id > 0;
    }
}
