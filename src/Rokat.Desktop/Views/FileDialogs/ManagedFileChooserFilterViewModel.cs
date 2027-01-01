using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Matches the glob patterns of an Avalonia file type and resolves its preferred suffix.</summary>
internal sealed class ManagedFileChooserFilterViewModel
{
    private readonly Regex[]? _patterns;
    private readonly string? _extension;
    public string Name { get; }

    public ManagedFileChooserFilterViewModel(FilePickerFileType filter)
    {
        Name = filter.Name;
        if (filter.Patterns is not { Count: > 0 } patterns || patterns.Contains("*.*") || patterns.Contains("*"))
            return;

        _patterns = patterns.Select(e => new Regex(@"\A" + Regex.Escape(e).Replace("\\*", ".*").Replace("\\?", ".") + @"\z",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
        _extension = patterns.FirstOrDefault(p => p.StartsWith("*.", StringComparison.Ordinal)
            && !p.AsSpan(2).ContainsAny('*', '?'))?[2..];
    }

    public bool Match(string filename) => _patterns == null || _patterns.Any(ext => ext.IsMatch(filename));

    public string? GetExtension(string? defaultExtension) =>
        !string.IsNullOrEmpty(defaultExtension) && Match(Path.ChangeExtension("file", defaultExtension))
            ? defaultExtension : _extension;

    public override string ToString() => Name;
}
