using System.Text.Json;

namespace Rokat.GameActivity.Rpc;

/// <summary>Validates game activity commands, publishes their bounded local state and returns RPC acknowledgements.</summary>
internal sealed class RpcActivityCommandHandler(Action<string, RpcActivity?> publish)
{
    public RpcActivityResponse Handle(string key, string applicationId, JsonElement root)
    {
        var command = Text(root, "cmd", 64) ?? "";
        var nonce = TryGet(root, "nonce", out var nonceElement) ? nonceElement.Clone() : (JsonElement?)null;
        JsonElement? data = null;
        string? error = null;
        switch (command)
        {
            case "SET_ACTIVITY" when TryGet(root, "args", out var args):
                {
                    if (!TryGet(args, "activity", out var activity) || activity.ValueKind == JsonValueKind.Null)
                    {
                        publish(key, null);
                    }
                    else if (activity.ValueKind == JsonValueKind.Object)
                    {
                        int? pid = TryGet(args, "pid", out var pidElement) && pidElement.ValueKind == JsonValueKind.Number &&
                                   pidElement.TryGetInt32(out var number) && number > 0
                            ? number
                            : null;
                        DateTimeOffset? start = null;
                        if (TryGet(activity, "timestamps", out var timestamps) &&
                            TryGet(timestamps, "start", out var startElement) &&
                            startElement.ValueKind == JsonValueKind.Number && startElement.TryGetInt64(out var unixStart))
                            try
                            {
                                var parsed = unixStart > 100000000000
                                    ? DateTimeOffset.FromUnixTimeMilliseconds(unixStart)
                                    : DateTimeOffset.FromUnixTimeSeconds(unixStart);
                                if (parsed > DateTimeOffset.UtcNow.AddYears(-1) &&
                                    parsed <= DateTimeOffset.UtcNow.AddMinutes(1)) start = parsed;
                            }
                            catch (ArgumentOutOfRangeException)
                            {
                            }

                        var type = TryGet(activity, "type", out var typeElement) &&
                                   typeElement.ValueKind == JsonValueKind.Number && typeElement.TryGetInt32(out var typeNumber)
                            ? typeNumber
                            : 0;
                        if (type != 0) publish(key, null);
                        else
                            publish(key, new RpcActivity(applicationId, pid, Text(activity, "name", 128), start,
                                Text(activity, "details", 128), Text(activity, "state", 128), DateTimeOffset.UtcNow));
                        data = activity.Clone();
                    }
                    else
                    {
                        error = "Invalid activity";
                    }
                }
                break;
            case "SUBSCRIBE" or "UNSUBSCRIBE":
                {
                    data = JsonSerializer.SerializeToElement(new RpcSubscriptionResponse(Text(root, "evt", 64)),
                        GameActivityJsonContext.Default.RpcSubscriptionResponse);
                }
                break;
            default:
                {
                    error = "Unsupported command";
                }
                break;
        }

        if (error is null) return new RpcActivityResponse(command, data, null, nonce);

        var errorData = JsonSerializer.SerializeToElement(new RpcErrorResponse(4000, error),
            GameActivityJsonContext.Default.RpcErrorResponse);
        return new RpcActivityResponse(command, errorData, "ERROR", nonce);
    }

    internal static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out value);
    }

    internal static string? Text(JsonElement root, string name, int max)
    {
        return TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.String &&
               value.GetString() is { } text
            ? text[..Math.Min(max, text.Length)]
            : null;
    }
}

internal sealed record RpcActivityResponse(string Cmd, JsonElement? Data, string? Evt, JsonElement? Nonce);
internal sealed record RpcSubscriptionResponse(string? Evt);
internal sealed record RpcErrorResponse(int Code, string Message);
