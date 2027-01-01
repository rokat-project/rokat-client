using System.Text.Json.Serialization;
using Rokat.Contracts;

namespace Rokat.Client.Transport.Generated;

[JsonSerializable(typeof(QuickNotificationRequest))]
[JsonSerializable(typeof(QuickNotificationReceived))]
[JsonSerializable(typeof(MemberModerationNotice))]
internal partial class AppApiJsonContext;
