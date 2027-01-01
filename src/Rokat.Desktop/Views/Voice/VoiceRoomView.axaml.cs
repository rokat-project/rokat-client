using Avalonia.Controls;

namespace Rokat.Desktop.Views.Voice;

/// <summary>Displays a voice room's participants and screen share previews.</summary>
public sealed partial class VoiceRoomView : UserControl
{
    public VoiceRoomView()
    {
        InitializeComponent();
        SizeChanged += (_, args) => RoomLayout.Classes.Set("compact", args.NewSize.Height <= 460);
    }
}
