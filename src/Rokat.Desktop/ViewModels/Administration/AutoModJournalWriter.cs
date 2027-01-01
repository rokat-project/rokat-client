using System.Text.Json;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Streams the complete filtered journal with permission checks between pages.</summary>
internal static class AutoModJournalWriter
{
    public static async Task<bool> WriteAsync(Stream stream, AutoModEventQuery query,
        Func<AutoModEventQuery, CancellationToken, Task<AutoModEventPageDto>> readPage,
        Func<bool> canRead, CancellationToken cancellationToken)
    {
        if (!canRead()) throw new OperationCanceledException(cancellationToken);
        await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartArray();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await readPage(query, cancellationToken);
            if (!canRead()) throw new OperationCanceledException(cancellationToken);
            foreach (var item in page.Events)
                JsonSerializer.Serialize(writer, item, RokatDesktopJsonContext.Default.AutoModEventDto);
            await writer.FlushAsync(cancellationToken);
            if (page.NextCursor is not null && !cursors.Add(page.NextCursor))
                throw new AppApiException(AppApiError.InvalidResponse);
            query = query with { Cursor = page.NextCursor };
        } while (query.Cursor is not null);

        writer.WriteEndArray();
        await writer.FlushAsync(cancellationToken);
        return true;
    }

}
