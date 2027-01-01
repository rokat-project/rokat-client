namespace Rokat.Platform.Windows.Video;

public sealed record WindowsCaptureBorderDiagnostic(
    string Stage,
    string Outcome,
    string? AccessStatus = null,
    string? ErrorType = null,
    int? HResult = null);
