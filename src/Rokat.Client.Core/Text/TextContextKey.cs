namespace Rokat.Client.Core.Text;

/// <summary>Identifies process-local text state for one server instance and profile.</summary>
public readonly record struct TextContextKey
{
    public TextContextKey(Guid instanceId, Guid profileId)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("Instance id is required.", nameof(instanceId));
        if (profileId == Guid.Empty) throw new ArgumentException("Profile id is required.", nameof(profileId));
        InstanceId = instanceId;
        ProfileId = profileId;
    }

    public Guid InstanceId { get; }
    public Guid ProfileId { get; }
}
