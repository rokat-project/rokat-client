using Rokat.Media.Input;

namespace Rokat.Media.Capture;

/// <summary>Lets a capture adapter stamp raw callback frames with the input binding revision.</summary>
public interface IMicrophoneCapturePushToTalkLatch
{
    void SetPushToTalkLatch(IPushToTalkLatch latch);
}
