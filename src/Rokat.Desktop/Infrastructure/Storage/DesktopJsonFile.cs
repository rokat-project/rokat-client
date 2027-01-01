using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rokat.Client.Application.Diagnostics;
using Serilog;

namespace Rokat.Desktop.Infrastructure.Storage;

/// <summary>Reads optional local JSON and atomically replaces saved values using independently owned temporary files.</summary>
internal static class DesktopJsonFile
{
    public static T? Read<T>(string path, JsonTypeInfo<T> jsonTypeInfo) where T : class
    {
        try
        {
            var bytes = DesktopProfileFiles.Read(path);
            try
            {
                return JsonSerializer.Deserialize(bytes, jsonTypeInfo);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Logger.WriteSafeFailure(exception, "ReadLocalJson", stage: jsonTypeInfo.Type.Name);
            return null;
        }
    }

    public static void Write<T>(string path, T value, JsonTypeInfo<T> jsonTypeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo);
        try
        {
            DesktopProfileFiles.Write(path, bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
