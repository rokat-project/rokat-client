using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Lucide.Avalonia;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Exposes the active room's manual microphone gain in participant context menus.</summary>
public sealed partial class MainWindow
{
    private static void AddParticipantVolume(ContextMenu menu, Control anchor, ViewModels.Shell.MainWindowViewModel model, Guid userId)
    {
        var voice = model.Voice;
        if (voice is null) return;
        var participant = anchor.DataContext switch
        {
            Models.Voice.VoiceParticipantItem item => item,
            Models.Voice.VoiceChannelMemberItem member when model.ActiveContext?.Key == voice.CurrentVoiceServer
                                                            && member.ChannelId == voice.CurrentVoiceChannelId => voice.Participants
                .FirstOrDefault(item =>
                    item.UserId == userId && item.SessionId != Guid.Empty),
            _ => null
        };
        if (participant is null || participant.IsLocal || !voice.Participants.Contains(participant)) return;

        var label = new TextBlock { Text = Localization.Strings.Get("VoiceParticipantVolume") };
        var value = new TextBlock { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        value.Bind(TextBlock.TextProperty, CompiledBinding.Create((Models.Voice.VoiceParticipantItem item) => item.Volume,
            source: participant, stringFormat: "{0:0}%"));
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        heading.Children.Add(label);
        Grid.SetColumn(value, 1);
        heading.Children.Add(value);
        var slider = new Slider { Minimum = 0, Maximum = ParticipantPlaybackGain.MaximumPercent, TickFrequency = 1, IsSnapToTickEnabled = true };
        slider.Bind(RangeBase.ValueProperty, CompiledBinding.Create((Models.Voice.VoiceParticipantItem item) => item.Volume,
            source: participant, mode: BindingMode.TwoWay));
        var content = new StackPanel { Spacing = 4, MinWidth = 220 };
        content.Children.Add(heading);
        content.Children.Add(slider);
        menu.Items.Add(new MenuItem
        {
            Header = content,
            Icon = MenuIcon(LucideIconKind.Volume2),
            StaysOpenOnClick = true
        });
    }
}
