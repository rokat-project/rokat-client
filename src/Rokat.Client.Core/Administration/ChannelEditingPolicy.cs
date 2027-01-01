namespace Rokat.Client.Core.Administration;

/// <summary>Decides which channel drafts the client can submit using the latest authoritative access facts.</summary>
public static class ChannelEditingPolicy
{
    public static bool CanEditBasics(ChannelPermission permissions, bool isAfk, bool ownsTemporaryRoom = false)
    {
        return !isAfk && (ownsTemporaryRoom ||
                          (permissions & (ChannelPermission.ManageChannels | ChannelPermission.ManageChannel)) != 0);
    }

    public static bool CanEditAccess(ChannelPermission permissions, bool isAfk, bool ownsTemporaryRoom = false)
    {
        return !isAfk && (ownsTemporaryRoom || permissions.HasFlag(ChannelPermission.ManageChannels));
    }

    public static bool CanChooseParent(ChannelType type, bool temporary)
    {
        return type != ChannelType.Category && !temporary;
    }

    public static bool AreBasicsValid(string name, int position)
    {
        return name.Trim().Length is > 0 and <= 128 && position >= 0;
    }

    public static bool IsVoiceDraftValid(int? capacity, int? bitrateKbps, int maximumBitrateKbps)
    {
        return capacity is null or > 0 && bitrateKbps is { } bitrate &&
               bitrate <= maximumBitrateKbps && MediaQualityPolicy.IsMicrophoneBitrate(bitrate);
    }
}
