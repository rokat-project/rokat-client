namespace Rokat.Client.Core.Files;

/// <summary>Rejects a changed or unverifiable source before resuming an existing upload.</summary>
public sealed class FileSourceChangedException() : IOException(
    "The selected file changed or cannot be verified against its upload checkpoint.");
