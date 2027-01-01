using System.Collections.ObjectModel;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reconciles participant rows in place to preserve the bound collection and its ordering.</summary>
internal static class ChannelParticipantPresentation
{
    public static void Reconcile(ObservableCollection<ChannelParticipantDto> participants,
        IReadOnlyList<ChannelParticipantDto> desired)
    {
        var users = desired.Select(item => item.UserId).ToHashSet();
        for (var index = participants.Count - 1; index >= 0; index--)
            if (!users.Contains(participants[index].UserId))
                participants.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            var item = desired[index];
            if (index < participants.Count && participants[index].UserId == item.UserId)
            {
                if (participants[index] != item) participants[index] = item;
                continue;
            }

            var previous = participants.FirstOrDefault(value => value.UserId == item.UserId);
            if (previous is not null) participants.Move(participants.IndexOf(previous), index);
            else participants.Insert(index, item);
            if (participants[index] != item) participants[index] = item;
        }

    }
}
