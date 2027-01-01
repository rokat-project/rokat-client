using System.Text.Json;
using System.Text.RegularExpressions;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Formats bot proposals and suggests unique command namespaces for new installations.</summary>
internal static partial class BotIntegrationPresentation
{
    [GeneratedRegex("^[a-z][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandNamespacePattern();

    [GeneratedRegex("[^a-z0-9_-]")]
    private static partial Regex InvalidCommandNamespaceCharacters();

    public static bool IsValidNamespace(string value) => CommandNamespacePattern().IsMatch(value);

    public static string SuggestNamespace(string? name, IEnumerable<string> existing)
    {
        var namespaces = existing.ToArray();
        var candidate = InvalidCommandNamespaceCharacters().Replace((name ?? "bot").ToLowerInvariant(), string.Empty);
        if (candidate.Length == 0 || candidate[0] is < 'a' or > 'z') candidate = "bot";
        candidate = candidate[..Math.Min(28, candidate.Length)];
        var suffix = 1;
        var unique = candidate;
        while (namespaces.Any(value => string.Equals(value, unique, StringComparison.OrdinalIgnoreCase)))
            unique = candidate + ++suffix;
        return unique;
    }

    public static IEnumerable<string> DescribeProposal(BotInstallationDto source)
    {
        if (source.ProposedManifest is not { } proposed) yield break;
        yield return source.Manifest.Version + " → " + proposed.Version;
        foreach (var required in proposed.RequiredPermissions.Except(source.Manifest.RequiredPermissions)
                     .Where(source.Manifest.OptionalPermissions.Contains))
            yield return "+ " + Strings.Get(BotPermissionChoice.TitleKey(required));
        foreach (var added in proposed.RequiredPermissions.Concat(proposed.OptionalPermissions)
                     .Except(source.Manifest.RequiredPermissions.Concat(source.Manifest.OptionalPermissions)))
            yield return "+ " + Strings.Get(BotPermissionChoice.TitleKey(added));
        foreach (var removed in source.Manifest.RequiredPermissions.Concat(source.Manifest.OptionalPermissions)
                     .Except(proposed.RequiredPermissions.Concat(proposed.OptionalPermissions)))
            yield return "− " + Strings.Get(BotPermissionChoice.TitleKey(removed));
        foreach (var command in proposed.Commands.Where(command => !source.Manifest.Commands.Any(old =>
                     old.Key == command.Key && JsonSerializer.Serialize(old,
                         RokatDesktopJsonContext.Default.BotCommandDefinitionDto) ==
                     JsonSerializer.Serialize(command, RokatDesktopJsonContext.Default.BotCommandDefinitionDto))))
            yield return "+ /" + source.CommandNamespace + " " + command.Key;
        foreach (var command in source.Manifest.Commands.Where(command =>
                     proposed.Commands.All(next => next.Key != command.Key)))
            yield return "− /" + source.CommandNamespace + " " + command.Key;
    }

}
