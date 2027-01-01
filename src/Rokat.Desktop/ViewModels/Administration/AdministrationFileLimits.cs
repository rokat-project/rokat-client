namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Tracks the confirmed file limits and builds versioned updates from the editor values in MiB.</summary>
internal sealed class AdministrationFileLimits
{
    private const decimal BytesPerMiB = 1048576m;
    private long? _version;
    public (decimal MaximumFileMiB, decimal QuotaMiB) Saved { get; private set; }

    public static bool IsValid(decimal maximum, decimal quota) =>
        maximum > 0 && quota >= maximum && quota <= long.MaxValue / BytesPerMiB && maximum * BytesPerMiB >= 1;

    public bool HasChanges(decimal maximum, decimal quota) => _version.HasValue && (maximum, quota) != Saved;

    public void Apply(FileStorageUsageDto usage)
    {
        _version = usage.Version;
        Saved = (usage.MaximumFileSizeBytes / BytesPerMiB, usage.QuotaBytes / BytesPerMiB);
    }

    public void Reset()
    {
        Saved = default;
        _version = null;
    }

    public UpdateFileStorageSettingsRequest CreateRequest(decimal maximum, decimal quota) =>
        new(Guid.NewGuid(), checked((long)(maximum * BytesPerMiB)), checked((long)(quota * BytesPerMiB)),
            _version ?? throw new InvalidOperationException("File limits have not been loaded."));
}
