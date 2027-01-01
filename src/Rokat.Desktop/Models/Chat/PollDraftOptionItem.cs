using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Counts the Unicode scalars that will be submitted for one poll option.</summary>
public sealed partial class PollDraftOptionItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CharacterCount))]
    [NotifyPropertyChangedFor(nameof(ShowCharacterCount))]
    public partial string Text { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ErrorText))]
    public partial string? ErrorKey { get; internal set; }
    public bool HasError => ErrorKey is not null;
    public TextValue ErrorText => PollDraftItem.FieldError(ErrorKey, PollDraftItem.OptionLimit);
    public string CharacterCount => $"{Text.Trim().EnumerateRunes().Count()} / {PollDraftItem.OptionLimit}";
    public bool ShowCharacterCount => Text.Trim().EnumerateRunes().Count() >= PollDraftItem.OptionLimit * 0.8;
}
