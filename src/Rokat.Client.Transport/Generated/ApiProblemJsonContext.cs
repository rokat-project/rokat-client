using System.Text.Json.Serialization;

namespace Rokat.Client.Transport.Generated;

/// <summary>Adds metadata for transport-only payload types alongside the generated API metadata.</summary>
[JsonSerializable(typeof(Http.HttpAppApi.ProblemEnvelope))]
[JsonSerializable(typeof(Http.OfficialNewsHttpSource.OfficialNewsDocument))]
[JsonSerializable(typeof(Realtime.SignalRTextRealtimeClient.SessionRevokedNotice))]
internal partial class AppApiJsonContext;
