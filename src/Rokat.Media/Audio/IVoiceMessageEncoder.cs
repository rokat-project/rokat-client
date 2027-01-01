namespace Rokat.Media.Audio;

/// <summary>Encodes the bounded temporary PCM wave file using the application's media adapter.</summary>
public interface IVoiceMessageEncoder
{
    Task EncodeAsync(string wavePath, string destinationPath, CancellationToken cancellationToken = default);
}

/// <summary>Owns a private local Ogg Opus draft until it is sent or discarded.</summary>
public sealed class VoiceMessageDraft(string localPath, TimeSpan duration, long size) : IDisposable
{
    private int _disposed;
    public string LocalPath { get; } = localPath;
    public TimeSpan Duration { get; } = duration;
    public long Size { get; } = size;
    public static string ContentType => "audio/ogg";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            File.Delete(LocalPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
