using System.Text.Json;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Persists a bounded personal MRU emoji list and rejects invalid emoji selections.</summary>
public sealed class EmojiRecentStore
{
    public const int MaximumCount = 32;
    private readonly string _path;
    private readonly IProfileFileAccess? _fileAccess;
    private readonly Lock _gate = new();
    private List<string> _recent = [];
    private int _loadFailureReported;
    private int _saveFailureReported;

    public EmojiRecentStore(string path, IProfileFileAccess? fileAccess = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _fileAccess = fileAccess;
        Load();
    }

    public IReadOnlyList<string> Items
    {
        get
        {
            lock (_gate)
            {
                return (string[])[.. _recent];
            }
        }
    }

    public bool TryRemember(string symbol)
    {
        if (!EmojiPickerPolicy.IsSelectable(symbol)) return false;
        lock (_gate)
        {
            _recent.RemoveAll(item => string.Equals(item, symbol, StringComparison.Ordinal));
            _recent.Insert(0, symbol);
            if (_recent.Count > MaximumCount) _recent.RemoveRange(MaximumCount, _recent.Count - MaximumCount);
            Save();
        }

        return true;
    }

    private void Load()
    {
        try
        {
            if (_fileAccess is null && (!File.Exists(_path) || new FileInfo(_path).Length > 32_768)) return;
            var bytes = _fileAccess?.Read(_path) ?? File.ReadAllBytes(_path);
            if (bytes.Length > 32_768) return;
            _recent =
            [
                .. (JsonSerializer.Deserialize(bytes, ClientCoreJsonContext.Default.StringArray) ?? [])
                    .Where(TextReactionPolicy.IsValidEmoji).Distinct(StringComparer.Ordinal).Take(MaximumCount)
            ];
            Interlocked.Exchange(ref _loadFailureReported, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            if (exception is not (FileNotFoundException or DirectoryNotFoundException)
                && Interlocked.Exchange(ref _loadFailureReported, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "Text.EmojiRecentPreferences", stage: "Load",
                    failureCode: "PreferenceUnavailable");
        }
    }

    private void Save()
    {
        try
        {
            var serialized = JsonSerializer.SerializeToUtf8Bytes(_recent, ClientCoreJsonContext.Default.ListString);
            if (_fileAccess is not null)
            {
                _fileAccess.Write(_path, serialized);
                Interlocked.Exchange(ref _saveFailureReported, 0);
                return;
            }

            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, serialized);
            File.Move(temporary, _path, true);
            Interlocked.Exchange(ref _saveFailureReported, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (Interlocked.Exchange(ref _saveFailureReported, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "Text.EmojiRecentPreferences", stage: "Save",
                    failureCode: "PreferenceUnavailable");
        }
    }
}
