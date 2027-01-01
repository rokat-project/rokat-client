using Avalonia.Media.Imaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Contracts.Catalog;
using Rokat.Desktop.Services.Images;
using Serilog;
using SkiaSharp;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Limits icon work across both discovery tabs. Only a visible row owns a decoded bitmap.</summary>
internal sealed class DiscoveryIconLoader(Func<PublicListing, CancellationToken, Task<byte[]?>> readIcon) : IDisposable
{
    // Catalog responses are capped at 256 KiB each. Keep at most 8 MiB of encoded data for scrolling back.
    private const int CachedIcons = 32;
    private readonly Queue<(DiscoveryListingCard Card, byte[]? Bytes)> _recent = new();
    private readonly SemaphoreSlim _slots = new(4);
    private readonly CancellationTokenSource _lifetime = new();

    internal async Task<Bitmap?> LoadAsync(object row, CancellationToken visibility)
    {
        if (_lifetime.IsCancellationRequested) return null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, visibility);
        var token = request.Token;
        try
        {
            await _slots.WaitAsync(token);
            try
            {
                var bytes = row switch
                {
                    DiscoveryNetworkCandidate network => network.Candidate.Card?.Icon,
                    DiscoveryListingCard card => await ReadCatalogIconAsync(card, token),
                    _ => null
                };
                if (bytes is not { Length: > 0 } || token.IsCancellationRequested) return null;
                var bitmap = await Task.Run(() => Decode(bytes), token);
                if (!token.IsCancellationRequested) return bitmap;
                bitmap?.Dispose();
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Logger.WriteSafeFailure(error, "Discovery.LoadIcon");
        }
        return null;
    }

    private async Task<byte[]?> ReadCatalogIconAsync(DiscoveryListingCard card, CancellationToken token)
    {
        foreach (var cached in _recent)
            if (cached.Card == card) return cached.Bytes;

        var bytes = await readIcon(card.Listing, token);
        token.ThrowIfCancellationRequested();
        if (_recent.Count == CachedIcons) _recent.Dequeue();
        _recent.Enqueue((card, bytes));
        return bytes;
    }

    private static Bitmap? Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width > 1024 || codec.Info.Height > 1024 ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            return null;
        AvatarImageProcessor.Validate(codec);
        using var stream = new MemoryStream(bytes, writable: false);
        const int maxEdge = 128;
        if (Math.Max(codec.Info.Width, codec.Info.Height) <= maxEdge) return new Bitmap(stream);
        return codec.Info.Width >= codec.Info.Height
            ? Bitmap.DecodeToWidth(stream, maxEdge)
            : Bitmap.DecodeToHeight(stream, maxEdge);
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _recent.Clear();
    }
}
