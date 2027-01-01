using Microsoft.AspNetCore.SignalR.Client;

namespace Rokat.Client.Transport.Realtime;

/// <summary>Receives content-free rule invalidations and current-profile timeout state over the authenticated transport.</summary>
public sealed partial class SignalRTextRealtimeClient
{
    public event Func<AutoModChangedNotice, Task>? AutoModChanged;
    public event Func<AutoModSettingsDto, Task>? AutoModSettingsChanged;
    public event Func<MemberTimeoutDto, Task>? MemberTimeoutChanged;

    private void InitializeAutoModEvents(HubConnection connection)
    {
        connection.On<AutoModChangedNotice>("AutoModChanged", notice => PublishAsync(AutoModChanged, notice));
        connection.On<AutoModSettingsDto>("AutoModSettingsChanged",
            settings => PublishAsync(AutoModSettingsChanged, settings));
        connection.On<MemberTimeoutDto>("MemberTimeoutChanged", notice => PublishAsync(MemberTimeoutChanged, notice));
    }
}
