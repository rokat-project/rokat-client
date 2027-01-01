using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Describes connection state and errors without resolving translations.</summary>
public sealed partial class TextChatViewModel
{
    private string? _errorKey;

    private void RefreshConnectionStateText()
    {
        ConnectionStateText = TextValue.Resource(_coordinator.State switch
        {
            TextConnectionState.Connected => "UiConnected",
            TextConnectionState.Reconnecting => "UiReconnecting",
            TextConnectionState.Bootstrapping => "TextLoading",
            TextConnectionState.Failed => "TextUnavailable",
            _ => "UiConnecting"
        });
    }
}
