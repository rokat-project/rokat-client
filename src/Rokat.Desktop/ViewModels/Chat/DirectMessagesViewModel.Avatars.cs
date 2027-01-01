using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Shares the channel chat's authorized avatars across conversations from all connected profiles.</summary>
public sealed partial class DirectMessagesViewModel
{
    private readonly Dictionary<TextContextKey, MemberDirectory> _avatarDirectories = [];

    public DirectMessageAvatar PeerAvatar { get; } = new();
    public DirectMessageAvatar OwnAvatar { get; } = new();

    internal void SetAvatarDirectory(TextContextKey key, MemberDirectory? directory)
    {
        if (_disposed || ReferenceEquals(_avatarDirectories.GetValueOrDefault(key), directory)) return;
        if (_avatarDirectories.Remove(key, out var previous)) previous.PropertyChanged -= OnAvatarDirectoryChanged;
        if (directory is not null)
        {
            _avatarDirectories.Add(key, directory);
            directory.PropertyChanged += OnAvatarDirectoryChanged;
        }
        RefreshAvatars(key, directory);
    }

    private void OnAvatarDirectoryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MemberDirectory.Rows)) return;
        foreach (var (key, directory) in _avatarDirectories)
            if (ReferenceEquals(directory, sender)) RefreshAvatars(key, directory);
    }

    private MemberDirectory? DirectoryFor(DirectConversationKey key) =>
        _avatarDirectories.GetValueOrDefault(new TextContextKey(key.InstanceId, key.ProfileId));

    private void RefreshAvatars(TextContextKey key, MemberDirectory? directory)
    {
        foreach (var row in _conversationRows)
            if (Matches(row.Key)) row.Avatar.SetMedia(directory?.GetAvatar(row.Key.PeerId));
        if (Selected is { } selected && Matches(selected.Key)) RefreshSelectedAvatars();

        return;

        bool Matches(DirectConversationKey conversation) =>
            conversation.InstanceId == key.InstanceId && conversation.ProfileId == key.ProfileId;
    }

    private void RefreshSelectedAvatars()
    {
        var key = Selected?.Key ?? default;
        var directory = Selected is null ? null : DirectoryFor(key);
        PeerAvatar.SetMedia(directory?.GetAvatar(key.PeerId));
        PeerAvatar.Initials = Selected?.Initials;
        OwnAvatar.SetMedia(directory?.GetAvatar(key.ProfileId));
        OwnAvatar.Initials = directory?.DisplayNames.GetValueOrDefault(key.ProfileId) is { } name
            ? DisplayNameInitials.FromDisplayName(name)
            : null;
    }

    private void ClearAvatarDirectories()
    {
        foreach (var directory in _avatarDirectories.Values) directory.PropertyChanged -= OnAvatarDirectoryChanged;
        _avatarDirectories.Clear();
    }
}

/// <summary>Keeps the list's selection and keyboard focus stable while a directory snapshot arrives.</summary>
public sealed class DirectConversationRow
{
    internal DirectConversationRow(DirectConversationOverview overview, MemberDirectory? directory)
    {
        Overview = overview;
        Avatar.Initials = overview.Initials;
        Avatar.SetMedia(directory?.GetAvatar(overview.Key.PeerId));
    }

    public DirectConversationOverview Overview { get; }
    public DirectConversationKey Key => Overview.Key;
    public DirectMessageAvatar Avatar { get; } = new();
}

/// <summary>Holds a borrowed avatar and its fallback for a conversation or one side of the timeline.</summary>
public sealed partial class DirectMessageAvatar : ObservableObject
{
    private static readonly AvatarImageItem Empty = new();

    [ObservableProperty] public partial AvatarImageItem Media { get; private set; } = Empty;
    [ObservableProperty] public partial string? Initials { get; internal set; }

    internal void SetMedia(AvatarImageItem? avatar) => Media = avatar ?? Empty;
}
