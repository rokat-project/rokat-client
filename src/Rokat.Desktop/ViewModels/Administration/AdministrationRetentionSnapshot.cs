namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps all retention fields together when comparing, resetting or saving an editor draft.</summary>
internal readonly record struct AdministrationRetentionSnapshot(
    decimal RetentionDays, decimal UserRetentionDays, decimal AvatarRetentionDays,
    decimal LogRetentionDays, decimal ServiceRetentionDays, decimal MinimumFreeDiskPercent,
    decimal DeviceHistoryRetentionDays, decimal NetworkRetentionDays)
{
    public static AdministrationRetentionSnapshot Default => new(0, 0, 0, 30, 1, 10, 90, 30);

    public static AdministrationRetentionSnapshot From(DataStorageSettingsDto value) =>
        new(value.MessageRetentionDays, value.UserRetentionDays, value.AvatarRetentionDays,
            value.LogRetentionDays, value.ServiceRetentionDays, value.MinimumFreeDiskPercent,
            value.DeviceHistoryRetentionDays, value.NetworkRetentionDays);

    public UpdateDataStorageSettingsRequest CreateRequest() =>
        new(Guid.NewGuid(), checked((int)RetentionDays), checked((int)UserRetentionDays),
            checked((int)AvatarRetentionDays), checked((int)LogRetentionDays), checked((int)ServiceRetentionDays),
            checked((int)MinimumFreeDiskPercent), checked((int)DeviceHistoryRetentionDays))
        {
            NetworkRetentionDays = checked((int)NetworkRetentionDays)
        };
}
