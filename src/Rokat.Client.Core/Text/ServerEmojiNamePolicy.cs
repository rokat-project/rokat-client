using System.Text;

namespace Rokat.Client.Core.Text;

/// <summary>Validates editable emoji names and derives a valid suggestion from a selected file name.</summary>
public static class ServerEmojiNamePolicy
{
    public const int MaximumLength = 32;

    public static bool IsValid(string? name)
    {
        return name is { Length: >= 2 and <= MaximumLength } &&
               name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    public static string Suggest(string fileName)
    {
        var result = new StringBuilder();
        foreach (var character in Path.GetFileNameWithoutExtension(fileName.AsSpan()))
        {
            if (result.Length >= MaximumLength) break;
            if (char.IsAsciiLetterOrDigit(character) || character == '_') result.Append(character);
            else if (result.Length > 0 && result[^1] != '_') result.Append('_');
        }

        var name = result.ToString().Trim('_');
        return IsValid(name) ? name : "emoji";
    }
}
