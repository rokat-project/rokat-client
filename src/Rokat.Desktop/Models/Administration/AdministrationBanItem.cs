using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats one ban and delegates revocation to its owning server workspace.</summary>
public sealed class AdministrationBanItem(BanDto ban, string name, Func<Task> revoke)
{
    public Guid Id => ban.Id;

    public TextValue Name => !string.IsNullOrWhiteSpace(name) && name != ban.UserId?.ToString()
        ? TextValue.Raw(name)
        : TextValue.Resource(ban.UserId is null ? "AdminFormsUxDeviceBan" : "AdminFormsUxUnknownProfile");

    public bool IsActive => ban.IsActive;
    public TextValue State => TextValue.Resource(IsActive ? "AdminBanActive" : "AdminBanInactive");

    public TextValue Details => TextValue.Join(" · ", Reason, Expires);

    public TextValue Expires => ban.ExpiresAt is { } value
        ? TextValue.Resource("AdminBanUntil", TextValue.Raw("{0:g}", value.ToLocalTime()))
        : TextValue.Resource("UiPermanent");

    public TextValue Evidence => TextValue.Resource("AdminBanEvidence", ban.IpAddressCount, ban.Devices.Count);
    private string ProfileId => ban.UserId?.ToString() ?? "—";

    public TextValue Reason => string.IsNullOrWhiteSpace(ban.Reason)
        ? TextValue.Resource("AdminHistoryNoBanReason")
        : TextValue.Resource("AdminHistoryBanReason", ban.Reason);

    public string SearchText => $"{name} {Id} {ProfileId} {ban.IpAddress}";
    public IAsyncRelayCommand RevokeCommand { get; } = new AsyncRelayCommand(revoke);
}
