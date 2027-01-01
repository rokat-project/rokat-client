using System.Text.Json;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Tracks;
using Rokat.Media.Pion.Transport;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Connection;

internal sealed partial class PionConnection
{
    private readonly PionScreenPreviewReceiver _screenPreviews = new();

    public async Task<VideoFrame?> GetScreenPreviewAsync(MediaRemoteTrack track, CancellationToken ct)
    {
        if (_directNegotiation is not null || !track.HasScreenPreview) return null;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(3));
        var route = Volatile.Read(ref _routes).FirstOrDefault(item => item.Track == track);
        if (route is null || Volatile.Read(ref _iceRecovery) is not null) return null;
        var request = new PionScreenPreviewRequest(route.Slot, route.Epoch, track.ParticipantIdentity);
        var result = await _screenPreviews.ReadAsync(request,
            (message, token) => bridge.SendJsonAsync(2, message, PionJsonContext.Default.PionScreenPreviewRequest, token),
            cancel.Token).ConfigureAwait(false);
        if (!cancel.IsCancellationRequested && Tracks.Contains(track)) return result;
        result?.Dispose();
        return null;
    }

    private async Task ReadRostersAsync()
    {
        try
        {
            await foreach (var roster in _rosters.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                await UpdateCatalogAsync(() => Volatile.Write(ref _routes, ParseRoster(roster)), _lifetime.Token, rosterChanged: true)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        {
            await CloseTransportAsync().ConfigureAwait(false);
        }
    }

    private RemoteRoute[] ParseRoster(PionRosterTrack[] roster)
    {
        var ready = _ready!;
        var routes = new RemoteRoute?[ready.RoomSize * ready.SourceCount];
        foreach (var entry in roster)
        {
            var source = entry.Source switch
            {
                "microphone" => MediaTrackSource.Microphone,
                "screen-audio" => MediaTrackSource.ScreenAudio,
                "screen" => MediaTrackSource.Screen,
                "camera" => MediaTrackSource.Camera,
                _ => (MediaTrackSource?)null
            };
            if (source is null || entry.Slot < 0 || entry.Slot >= ready.RoomSize || entry.Slot == ready.Slot ||
                SourceIndex(source.Value) >= ready.SourceCount || string.IsNullOrWhiteSpace(entry.Identity)) continue;
            var prefix = source == MediaTrackSource.Microphone ? "opus" : entry.Source;
            var track = new MediaRemoteTrack($"{prefix}-{entry.Slot}-{entry.Epoch}-{entry.Identity}", entry.Identity, entry.Source,
                source is MediaTrackSource.Screen or MediaTrackSource.Camera ? MediaTrackKind.Video : MediaTrackKind.Audio,
                source, source == MediaTrackSource.Microphone ? entry.IsMuted : null)
            {
                HasScreenPreview = _directNegotiation is null && source == MediaTrackSource.Screen &&
                                   entry.ScreenPreview && entry.Epoch > 0
            };
            var index = entry.Slot * ready.SourceCount + SourceIndex(source.Value);
            MediaVideoFormat? videoFormat = null;
            if (track.Kind == MediaTrackKind.Video)
            {
                if (source == MediaTrackSource.Screen && entry.Codec is not (null or "av1" or "h264")) continue;
                var codec = source == MediaTrackSource.Screen && entry.Codec == "h264"
                    ? MediaVideoCodec.H264
                    : MediaVideoCodec.Av1;
                videoFormat = new MediaVideoFormat(entry.Width ?? 320, entry.Height ?? 180,
                    entry.FramesPerSecond ?? 10, entry.TargetBitrateKbps, codec);
                try { videoFormat.Validate(); }
                catch (ArgumentOutOfRangeException) { continue; }
            }
            routes[index] = new RemoteRoute(index, entry.Slot, entry.Source, track, videoFormat, Epoch: entry.Epoch);
        }
        return [.. routes.OfType<RemoteRoute>()];
    }

    private bool _catalogDirty;

    private async Task UpdateCatalogAsync(Action update, CancellationToken ct, bool rosterChanged = false,
        Func<bool>? hasChange = null)
    {
        await _catalog.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!_catalogDirty && hasChange is not null && !hasChange()) return;
            _catalogDirty = true;
            update();
            var wanted = _routes.Where(route => MediaVideoReceptionPolicy.Allows(route.Track, _selected,
                    _thumbnail, _videoEnabled,
                    route.Track.Source == MediaTrackSource.ScreenAudio
                        ? _routes.FirstOrDefault(r => r.Slot == route.Slot &&
                            r.Track.Source == MediaTrackSource.Screen)?.Track.TrackId
                        : null))
                .Select(ApplyDisplaySize)
                .ToDictionary(route => route.Index);
            var previous = Volatile.Read(ref _subscriptions);
            for (var i = 0; i < previous.Length; i++)
            {
                if (previous[i] is not { } subscription ||
                    wanted.TryGetValue(i, out var target) && target.Track.TrackId == subscription.Track.TrackId &&
                    target.VideoFormat == subscription.VideoFormat &&
                    (target.SourceFormat ?? target.VideoFormat) == subscription.SourceVideoFormat)
                    continue;
                await ControlAsync(new PionControl("subscribe", SourceName(subscription.Track.Source!.Value),
                    false, i / _ready!.SourceCount), ct).ConfigureAwait(false);
                Volatile.Write(ref previous[i], null);
                await subscription.DisposeAsync().ConfigureAwait(false);
                unsubscribed(subscription);
            }
            var allAccepted = true;
            foreach (var route in wanted.Values.Where(route => previous[route.Index] is null))
            {
                if (!await ControlAsync(new PionControl("subscribe", route.Source, true, route.Slot,
                        route.Track.ParticipantIdentity, SpatialLayer: route.SpatialLayer), ct).ConfigureAwait(false))
                {
                    allAccepted = false;
                    continue;
                }
                byte[]? keyframeRequest = route.Track.Source switch
                {
                    MediaTrackSource.Screen => [checked((byte)route.Slot), 2,
                        route.VideoFormat?.Codec == MediaVideoCodec.H264 ? (byte)2 : (byte)1],
                    MediaTrackSource.Camera => [checked((byte)route.Slot), 3],
                    _ => null
                };
                Func<CancellationToken, Task>? requestVideoKeyframe = keyframeRequest is null ? null :
                    token => bridge.SendAsync(19, keyframeRequest, token);
                var subscription = new PionSubscription(route.Track, opus, video,
                    route.VideoFormat, route.SourceFormat, requestVideoKeyframe);
                Volatile.Write(ref previous[route.Index], subscription);
                subscribed(subscription);
            }
            _catalogDirty = !allAccepted;
            if (!rosterChanged) return;
            var tracks = _routes.Select(route => route.Track).ToArray();
            if (tracks.SequenceEqual(Tracks)) return;
            Volatile.Write(ref _tracks, tracks);
            tracksChanged(++_revision, tracks);
        }
        finally
        {
            _catalog.Release();
        }
    }

    private RemoteRoute ApplyDisplaySize(RemoteRoute route)
    {
        if (route.VideoFormat is not { } format) return route;
        var viewport = MediaVideoDisplayPolicy.SelectViewport(route.Track.Source,
            route.Track.TrackId == _thumbnail, _videoDisplaySize);
        if (viewport is not { } size) return route;
        var scale = Math.Min(1d, Math.Min((double)size.Width / format.Width, (double)size.Height / format.Height));
        var width = Math.Max(1, (int)Math.Floor(format.Width * scale));
        var height = Math.Max(1, (int)Math.Floor(format.Height * scale));
        if (width > 1) width &= ~1;
        if (height > 1) height &= ~1;
        if (route.Track.Source != MediaTrackSource.Camera)
            return route with
            {
                SourceFormat = format,
                VideoFormat = format with { Width = width, Height = height },
                SpatialLayer = null
            };

        var layer = width <= (format.Width + 3) / 4 && height <= (format.Height + 3) / 4 ? 0 :
            width <= (format.Width + 1) / 2 && height <= (format.Height + 1) / 2 ? 1 : 2;
        // Keep a decoder for each operating point. The presenter fits it to the actual viewport.
        var shift = 2 - layer;
        return route with
        {
            SourceFormat = format,
            VideoFormat = format with
            {
                Width = Math.Max(1, format.Width >> shift),
                Height = Math.Max(1, format.Height >> shift)
            },
            SpatialLayer = layer
        };
    }

    private sealed record RemoteRoute(int Index, int Slot, string Source, MediaRemoteTrack Track,
        MediaVideoFormat? VideoFormat = null, MediaVideoFormat? SourceFormat = null, int? SpatialLayer = null,
        long Epoch = 0);
}
