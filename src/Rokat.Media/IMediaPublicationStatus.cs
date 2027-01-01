namespace Rokat.Media;

/// <summary>Reports capture/publish completion and failures even when the caller is not awaiting StopAsync.</summary>
public interface IMediaPublicationStatus
{
    Task Completion { get; }
    Exception? Failure { get; }
}
