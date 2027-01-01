using System.Globalization;
using System.Net;
using System.Text;

namespace Rokat.GameActivity.Rpc;

/// <summary>Reads bounded local RPC HTTP requests and writes JSON responses.</summary>
internal static class RpcHttpProtocol
{
    public static bool IsLoopbackHost(string value)
    {
        if (!Uri.TryCreate("http://" + value, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));
    }

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = query.AsSpan().TrimStart('?');
        foreach (var range in text.Split('&'))
        {
            var item = text[range];
            if (item.IsEmpty) continue;
            var equals = item.IndexOf('=');
            var key = Uri.UnescapeDataString(equals < 0 ? item : item[..equals]);
            if (!result.ContainsKey(key))
                result.Add(key, equals < 0 ? string.Empty : Uri.UnescapeDataString(item[(equals + 1)..]));
        }

        return result;
    }

    public static async Task<(string Method, string Target, Dictionary<string, string> Headers)?> ReadRequestAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new byte[16384];
        var length = 0;
        while (length < bytes.Length)
        {
            if (await stream.ReadAsync(bytes.AsMemory(length, 1), cancellationToken).ConfigureAwait(false) != 1)
                return null;
            length++;
            if (length >= 4 && bytes[length - 4] == 13 && bytes[length - 3] == 10 && bytes[length - 2] == 13 &&
                bytes[length - 1] == 10) break;
        }

        if (length == bytes.Length) return null;
        var lines = Encoding.ASCII.GetString(bytes, 0, length).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[1].Length > 4096 || !first[1].StartsWith('/') ||
            first[1].StartsWith("//", StringComparison.Ordinal) || first[2] != "HTTP/1.1") return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0 || !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim())) return null;
        }

        return (first[0], first[1], headers);
    }

    public static async Task WriteResponseAsync(Stream stream, int status, string reason, string content,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(content);
        await stream
            .WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"),
                cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Memory<byte>> ReadChunkedBodyAsync(Stream stream, int maximumBytes,
        CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        var single = new byte[1];
        var delimiter = new byte[2];
        for (var chunks = 0; chunks < 1024; chunks++)
        {
            var line = new StringBuilder();
            while (line.Length < 128)
            {
                await stream.ReadExactlyAsync(single, cancellationToken).ConfigureAwait(false);
                if (single[0] == '\n') break;
                line.Append((char)single[0]);
            }

            var text = line.ToString();
            if (line.Length >= 128 || !text.EndsWith('\r') ||
                !int.TryParse(text.Trim().Split(';', 2)[0], NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out var size) || size < 0 || payload.Length + size > maximumBytes)
                throw new IOException("Invalid or oversized HTTP chunk");
            if (size == 0)
            {
                await stream.ReadExactlyAsync(delimiter, cancellationToken).ConfigureAwait(false);
                if (delimiter[0] != 13 || delimiter[1] != 10) throw new IOException("HTTP trailers are unsupported");
                return payload.Capacity <= maximumBytes
                    ? payload.GetBuffer().AsMemory(0, checked((int)payload.Length))
                    : payload.ToArray();
            }

            var offset = checked((int)payload.Length);
            payload.SetLength(offset + size);
            await stream.ReadExactlyAsync(payload.GetBuffer().AsMemory(offset, size), cancellationToken)
                .ConfigureAwait(false);
            await stream.ReadExactlyAsync(delimiter, cancellationToken).ConfigureAwait(false);
            if (delimiter[0] != 13 || delimiter[1] != 10) throw new IOException("Invalid chunk delimiter");
        }

        throw new IOException("Too many HTTP chunks");
    }
}
