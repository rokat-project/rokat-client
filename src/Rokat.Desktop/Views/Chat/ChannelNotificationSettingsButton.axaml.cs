using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Opens the current channel's notification settings from a chat or forum header.</summary>
public sealed partial class ChannelNotificationSettingsButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public ChannelNotificationSettingsButton()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
