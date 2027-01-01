namespace Rokat.Media;

/// <summary>Signals the effective local microphone gate through native publication metadata while PCM processing stays independent.</summary>
public interface IMediaPublicationMuteControl
{
    void SetMuted(bool muted);
}
