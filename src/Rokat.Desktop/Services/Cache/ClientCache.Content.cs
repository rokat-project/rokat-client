using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Retains one plain-text excerpt per authorized reference using the shared client memory and load budgets.</summary>
public sealed partial class ClientCache
{
    public async Task WriteContentAsync(FileContentCacheKey key, IFileContentApi api, string accessToken,
        int maximumLines, Stream destination, CancellationToken token)
    {
        if (maximumLines is not FileContentKinds.CollapsedLines and not FileContentKinds.ExpandedLines)
            throw new ArgumentOutOfRangeException(nameof(maximumLines));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = lifetime.Token;
        var id = "text:" + ImageFileCache.Hash(
            $"{key.ServerAddress.AbsoluteUri}|{key.InstanceId:D}|{key.UserId:D}|{key.FileId:D}|" +
            $"{key.ReferenceId:D}|{key.Attachment}|{key.Version}|{key.FileName}|{accessToken}");
        var content = Find<byte[]>(id) ?? await LoadSharedAsync(id, async readToken =>
        {
            if (Find<byte[]>(id) is { } resident) return resident;
            using var output = new MemoryStream();
            await api.ReadFileContentAsync(key.ServerAddress, accessToken, key.ReferenceId, key.Attachment,
                FileContentKinds.ExpandedLines, output, readToken).ConfigureAwait(false);
            if (output.Length > FileContentKinds.MaximumExcerptCharacters * 4 + 4)
                throw new InvalidDataException("The content excerpt exceeds its budget.");
            var bytes = output.ToArray();
            var budget = await ReserveAsync(bytes.LongLength + 512, readToken).ConfigureAwait(false);
            try
            {
                Publish(id, bytes, () => true, () =>
                {
                    budget.Dispose();
                    return Task.CompletedTask;
                }, readToken);
            }
            catch
            {
                budget.Dispose();
                throw;
            }

            return bytes;
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var length = content.Length;
        if (maximumLines == FileContentKinds.CollapsedLines)
        {
            var lines = 0;
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] == '\n' && i > 0 && content[i - 1] == '\r') continue;
                if (!(content[i] is (byte)'\r' or (byte)'\n' && ++lines == FileContentKinds.CollapsedLines)) continue;

                length = i;
                break;
            }
        }

        await destination.WriteAsync(content.AsMemory(0, length), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }
}
