using System.Text;
using System.Text.Json;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Serializes and writes an authorized metrics export to the selected destination.</summary>
internal static class AdministrationMetricsExport
{
    public static async Task WriteAsync(ServerMetricsPageResponse page,
        Func<CancellationToken, Action, Func<Stream, CancellationToken, Task>, Task> picker,
        Func<bool> canSelect, Func<bool> canWrite, CancellationToken token)
    {
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var jsonContext = new Infrastructure.Storage.RokatDesktopJsonContext(jsonOptions);
        var json = JsonSerializer.Serialize(page, jsonContext.ServerMetricsPageResponse);
        var accepted = false;
        try
        {
            await picker(token, () =>
            {
                if (!canSelect()) throw new OperationCanceledException(token);
                accepted = true;
            }, async (stream, writeToken) =>
            {
                writeToken.ThrowIfCancellationRequested();
                var bytes = Encoding.UTF8.GetBytes(json);
                writeToken.ThrowIfCancellationRequested();
                if (!canWrite()) throw new OperationCanceledException(writeToken);
                stream.SetLength(0);
                await stream.WriteAsync(bytes, writeToken);
            });
        }
        catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception) when (token.IsCancellationRequested || !canWrite() || (!accepted && !canSelect()))
        {
        }
    }
}
