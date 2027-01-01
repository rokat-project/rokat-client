using Avalonia.Media.Imaging;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Services.Files;

/// <summary>Holds one display's reference to an audio thumbnail and its optional tags.</summary>
public sealed class AudioPreview(string? title, string? artist, Bitmap? cover) : IDisposable
{
    private IDisposable? _owner = cover;

    internal static AudioPreview FromLease(string? title, string? artist, ImagePreview.Lease? lease) =>
        new(title, artist, lease?.Image) { _owner = lease };

    public string? Title { get; } = title;
    public string? Artist { get; } = artist;
    public Bitmap? Cover { get; } = cover;

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Dispose();
}
