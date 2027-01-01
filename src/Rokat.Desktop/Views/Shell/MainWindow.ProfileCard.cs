using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.ViewModels.Chat;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Opens one viewport-bounded profile flyout from member, message and voice affordances.</summary>
public sealed partial class MainWindow
{
    private void OnProfileTargetPressed(object? _, PointerPressedEventArgs args)
    {
        if (args.Source is not Visual visual || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var control = visual.GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(item => Equals(item.Tag, "ProfileTarget"));
        if (control is null or Button) return;
        OpenProfileCard(control, args);
    }

    private void OnProfileTargetClick(object? _, RoutedEventArgs args)
    {
        if (args.Source is Button { Tag: "ProfileTarget" } control) OpenProfileCard(control, args);
    }

    private void OpenProfileCard(Control control, RoutedEventArgs args)
    {
        args.Handled = true;
        _ = ShowProfileCardAsync(control);
    }

    private void OnProfileMentionRequested(object? sender, ProfileMentionEventArgs args)
    {
        if (args.Source is not Control { DataContext: ChatMessageItem row } anchor ||
            _viewModel?.Chat is not { } chat || !chat.Messages.Contains(row) ||
            !row.ProfileMentions.Contains(args.Mention)) return;
        args.Handled = true;
        _ = ShowProfileCardAsync(anchor, args.Mention.UserId);
    }

    private async Task ShowProfileCardAsync(Control anchor, Guid? mentionedUserId = null)
    {
        if (_viewModel is not { } model) return;
        var direct = anchor.DataContext switch
        {
            DirectMessagesViewModel messages when ReferenceEquals(messages, model.DirectMessages) => messages.Selected?.Key,
            DirectMessageRow { IsOwn: false } row when ReferenceEquals(row.Owner, model.DirectMessages) &&
                row.Owner.Messages.Contains(row) => row.Owner.Selected?.Key,
            _ => null
        };
        var id = anchor.DataContext switch
        {
            MemberCardItem member => member.UserId,
            ChatMessageItem message => mentionedUserId ?? message.Message.AuthorId,
            Models.Voice.VoiceParticipantItem participant => participant.UserId,
            Models.Voice.VoiceChannelMemberItem participant => participant.UserId,
            _ => direct?.PeerId ?? Guid.Empty
        };
        if (id == Guid.Empty) return;
        _profileFlyout?.Hide();
        if (!anchor.IsAttachedToVisualTree()) return;
        // Start before assigning the new flyout: closing the previous scope must not close this one.
        var loading = direct is { } key ? model.OpenDirectProfileCardAsync(key) : model.OpenProfileCardAsync(id);
        var panel = new StackPanel { Spacing = 8 };
        var placeholder = new Border { Height = 260 };
        placeholder.Bind(Border.BackgroundProperty, this.GetResourceObservable("RokatPanelBrush"));
        placeholder.Child = new LoadingSkeleton { Kind = LoadingSkeletonKind.Profile };
        panel.Children.Add(placeholder);
        if (anchor.DataContext is Models.Voice.VoiceParticipantItem voice)
        {
            var volume = new Slider
            { Minimum = 0, Maximum = ParticipantPlaybackGain.MaximumPercent, Value = voice.Volume, Margin = new Thickness(12, 0, 12, 10) };
            volume.PropertyChanged += (_, args) =>
            {
                if (args.Property == RangeBase.ValueProperty) voice.Volume = volume.Value;
            };
            ToolTip.SetTip(volume, Localization.Strings.Get("VoiceParticipantVolume"));
            panel.Children.Add(volume);
        }

        var layout = new ScrollViewer
        {
            Content = panel,
            MaxHeight = Math.Max(160, Bounds.Height - 48),
            Width = Math.Min(340, Bounds.Width - 48),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var flyout = new Flyout
        {
            Content = layout,
            Placement = PlacementMode.Bottom
        };
        flyout.FlyoutPresenterClasses.Add("profileCard");
        _profileFlyout = flyout;
        var restoreFocus = false;
        void OnProfileEscape(object? sender, KeyEventArgs args)
        {
            if (args.Handled || args.Key != Key.Escape || args.KeyModifiers != KeyModifiers.None) return;
            restoreFocus = true;
            args.Handled = true;
            flyout.Hide();
        }
        void OnWindowProfileEscape(object? sender, KeyEventArgs args)
        {
            if (args.Source is Visual source &&
                source.GetSelfAndVisualAncestors().Any(item => ReferenceEquals(item, layout))) return;
            OnProfileEscape(sender, args);
        }
        layout.KeyDown += OnProfileEscape;
        AddHandler(KeyDownEvent, OnWindowProfileEscape, RoutingStrategies.Tunnel);
        flyout.Closed += (_, _) =>
        {
            layout.KeyDown -= OnProfileEscape;
            RemoveHandler(KeyDownEvent, OnWindowProfileEscape);
            if (!ReferenceEquals(_profileFlyout, flyout)) return;

            _profileFlyout = null;
            model.CloseProfileCard();
            if (restoreFocus)
                Dispatcher.UIThread.Post(() =>
                {
                    if (_profileFlyout is null && anchor.IsAttachedToVisualTree() &&
                        anchor is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                        anchor.Focus();
                });
        };
        flyout.ShowAt(anchor);
        var loaded = await loading;
        if (!ReferenceEquals(_profileFlyout, flyout)) return;
        if (!loaded || !anchor.IsAttachedToVisualTree())
        {
            flyout.Hide();
            return;
        }

        panel.Children[0] = new Profile.ProfileCardView { DataContext = model.ProfileCard };
    }
}
