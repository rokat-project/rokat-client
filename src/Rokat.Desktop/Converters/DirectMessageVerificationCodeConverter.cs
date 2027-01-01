using Avalonia.Data.Converters;

namespace Rokat.Desktop.Converters;

/// <summary>Arranges the verification code into two rows for the personal dialog's comparison card.</summary>
public static class DirectMessageVerificationCodeConverter
{
    public static FuncValueConverter<string, string> Rows { get; } = new(code => string.Join('\n',
        (code ?? string.Empty).Split(' ').Chunk(11).Select(row => string.Join(' ', row))));
}
