using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Voice;

/// <summary>Shows bot audio privacy and keeps an unconfirmed revocation visibly distinct from a completed disconnect.</summary>
internal static class BotMediaPresentation
{
    internal static TextValue Describe(string state)
    {
        return state is "RevocationPending" or "Unavailable"
            ? TextValue.Resource("BotMedia" + state)
            : TextValue.Resource("VoiceParticipantDeafened");
    }
}
