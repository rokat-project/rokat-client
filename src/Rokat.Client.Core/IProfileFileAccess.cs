namespace Rokat.Client.Core;

/// <summary>Reads and writes local files through the active profile's storage protection.</summary>
public interface IProfileFileAccess
{
    /// <summary>Reads a complete file, decrypting it when profile storage protection is enabled.</summary>
    byte[] Read(string path);

    /// <summary>Reads a complete file and reports the stored byte length before profile decryption.</summary>
    byte[] Read(string path, out long storedLength);

    /// <summary>Atomically writes a complete file, encrypting it when profile storage protection is enabled.</summary>
    void Write(string path, ReadOnlySpan<byte> data);

    /// <summary>Atomically writes a complete file and flushes it before publishing the new version.</summary>
    Task<long> WriteDurableAsync(string path, byte[] data, bool replace, CancellationToken cancellationToken);
}
