using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Services.Files;

/// <summary>Checks the current publication on the UI thread before each range and before exposing cached tags.</summary>
internal static class AudioPreviewReader
{
    public static async Task<AudioPreview> ReadAsync(FileContentCacheKey key, long length, IFilePlaybackApi api,
        Func<string> requireAccess, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var access = requireAccess();
            AudioPreview? result = null;
            try
            {
                result = await ClientCache.Shared.ReadAudioAsync(key, length, api, access, token, ValidateAsync);
                token.ThrowIfCancellationRequested();
                if (requireAccess() == access) return result;
                result.Dispose();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result?.Dispose();
                if (token.IsCancellationRequested || requireAccess() == access) throw;
            }

            // A credential was renewed while the publication remained readable. Retry in the new scope.
            Task ValidateAsync(CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (requireAccess() != access) throw new OperationCanceledException(ct);
            }, DispatcherPriority.Default, ct).GetTask();
        }
    }
}
