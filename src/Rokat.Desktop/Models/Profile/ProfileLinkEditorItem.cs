using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Profile;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Profile;

/// <summary>Owns an editable local link row without publishing changes before the profile is saved.</summary>
public sealed partial class ProfileLinkEditorItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLabelError), nameof(IsValid))]
    public partial string Label { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUrlError), nameof(ShowLabelError), nameof(IsValid), nameof(UrlError))]
    public partial string Url { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUrlError), nameof(ShowLabelError))]
    public partial bool ValidationRequested { get; internal set; }
    [ObservableProperty] public partial bool IsEditing { get; set; }

    public bool IsValid => ProfileDraft.IsValidLinkLabel(Label.Trim()) && ProfileDraft.IsValidLinkUrl(Url.Trim());
    public bool ShowUrlError => ValidationRequested && !ProfileDraft.IsValidLinkUrl(Url.Trim());
    public TextValue UrlError => TextValue.Resource(HasDuplicateScheme(Url.Trim())
        ? "ProfileLinkDuplicateScheme" : "ProfileLinkAddressInvalid");
    public bool ShowLabelError => ValidationRequested && !ShowUrlError && !ProfileDraft.IsValidLinkLabel(Label.Trim());

    private static bool HasDuplicateScheme(string address)
    {
        var start = address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
            address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        return start != 0 && (address.AsSpan(start).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                              address.AsSpan(start).StartsWith("http://", StringComparison.OrdinalIgnoreCase));
    }

    partial void OnUrlChanged(string value)
    {
        if (IsEditing) ValidationRequested = true;
    }
}
