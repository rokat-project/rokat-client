using System.Diagnostics;
using Avalonia.Threading;
using Rokat.Desktop.Models.Video;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;
using static Rokat.Desktop.Infrastructure.Collections.ObservableCollectionReconciler;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Discovers and reconciles camera, screen and screen audio sources.</summary>
public sealed partial class VideoViewModel
{
    private readonly VideoSourceRequests _sourceRequests = new();

    private string? SelectedAudioScreenId =>
        SelectedPublishSource is { Source: MediaTrackSource.Screen } source ? source.Id : null;

    private async Task RefreshSourcesAsync(bool refreshCameras)
    {
        if (_media is null || _publisherCancellation is not { } request) return;
        var token = request.Token;
        var version = Interlocked.Increment(ref _sourceVersion);
        var audioVersion = _sourceRequests.BeginAudio();
        var session = _media.PlaybackSession;
        var screenSourceId = SelectedAudioScreenId;
        var sources = await _media.GetVideoSourcesAsync(screenSourceId, refreshCameras ? null : Cameras.ToArray(),
            token).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || token.IsCancellationRequested || version != Interlocked.Read(ref _sourceVersion) ||
                !SameSession(session, _media?.PlaybackSession)) return;
            if (refreshCameras) _sourceRequests.LastCameraDiscovery = Stopwatch.GetTimestamp();
            var selectedId = SelectedPublishSource?.Id;
            var selectedKind = SelectedPublishSource?.Source;
            var camera = SelectedCamera?.Id;
            var screen = SelectedScreen?.Id;
            Replace(Cameras, sources.Cameras);
            Replace(Screens, sources.Screens);
            if (_publishedScreen is { } active &&
                Screens.FirstOrDefault(item => item.Id == active.Id) is { } current &&
                !string.IsNullOrWhiteSpace(current.DisplayName))
                _publishedScreen = current;
            SelectedCamera = Cameras.FirstOrDefault(item => item.Id == camera) ?? Cameras.FirstOrDefault();
            SelectedScreen = Screens.FirstOrDefault(item => item.Id == screen) ?? Screens.FirstOrDefault();
            var existing = PublishSources.ToDictionary(item => item.Id, StringComparer.Ordinal);

            _reconcilingPicker = true;
            try
            {
                Replace(PublishSources, sources.Cameras.Select(item => Choice(item, MediaTrackSource.Camera))
                    .Concat(sources.Screens.Select(item => Choice(item, MediaTrackSource.Screen))));
                Replace(ApplicationSources,
                    PublishSources.Where(item =>
                        item.Source == MediaTrackSource.Screen &&
                        item.Id.StartsWith("window:", StringComparison.Ordinal)));
                Replace(DisplaySources,
                    PublishSources.Where(item =>
                        item.Source == MediaTrackSource.Screen &&
                        !item.Id.StartsWith("window:", StringComparison.Ordinal)));
                Replace(CameraSources, PublishSources.Where(item => item.Source == MediaTrackSource.Camera));
            }
            finally
            {
                _reconcilingPicker = false;
            }

            SelectedPublishSource =
                PublishSources.FirstOrDefault(item => item.Id == selectedId && item.Source == selectedKind);
            _selectedSourceGone |= selectedId is not null && SelectedPublishSource is null;
            ApplyAudioSources(sources.AudioSources, screenSourceId, audioVersion);
            RefreshPresentation();
            UpdatePickerPreviews();
            return;

            PublishSourceChoice Choice(CaptureSource item, MediaTrackSource kind)
            {
                if (!existing.TryGetValue(item.Id, out var previous) || previous.Source != kind)
                    return new PublishSourceChoice(item, kind, UpdatePickerPreviews)
                    { SelectCommand = SelectPublishSourceCommand };

                previous.UpdateSource(item);
                return previous;
            }
        });
    }

    private async Task RefreshAudioSourcesAsync()
    {
        if (_media is null || _disposed || _publisherCancellation is not { } request) return;
        var token = request.Token;
        var version = _sourceRequests.BeginAudio();
        var session = _media.PlaybackSession;
        var screenSourceId = SelectedAudioScreenId;
        try
        {
            var sources = await _media.GetScreenAudioSourcesAsync(screenSourceId, token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || token.IsCancellationRequested ||
                    !SameSession(session, _media?.PlaybackSession)) return;
                ApplyAudioSources(sources, screenSourceId, version);
                RefreshPresentation();
            });
            if (!token.IsCancellationRequested && _sourceRequests.IsCurrent(version) &&
                SameSession(session, _media?.PlaybackSession))
                _sourceRequests.ClearFailure();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
                                      _sourceRequests.IsCurrent(version) &&
                                      SameSession(session, _media?.PlaybackSession))
        {
            if (_sourceRequests.RecordFailure())
                ClientFailureDiagnostics.Record(error, "Video.ScreenAudioSourceDiscovery",
                    stage: "GetScreenAudioSources",
                    failureCode: "SourceDiscoveryFailed",
                    instanceId: session?.Server.InstanceId,
                    channelId: session?.ChannelId,
                    sessionId: session?.SessionId);
        }
        catch (Exception)
        {
            // A superseded source query cannot update or report against the next room.
        }
    }

    private void RemoveOtherScreenAudioChoices()
    {
        for (var index = AudioSources.Count - 1; index >= 0; index--)
            if (!AudioSources[index].IsForScreen(SelectedAudioScreenId))
                AudioSources.RemoveAt(index);
    }

    private void ApplyAudioSources(IReadOnlyList<CaptureSource> sources, string? screenId, long version)
    {
        if (SelectedAudioScreenId != screenId || !_sourceRequests.TryApply(version)) return;
        var selectedId = SelectedAudio?.SourceId;
        Replace(AudioSources, new[] { new ScreenAudioChoice(null) }.Concat(
            sources.Select(item => new ScreenAudioChoice(item.Id, item.DisplayName, screenId))));
        SelectedAudio = AudioSources.FirstOrDefault(item => item.SourceId == selectedId) ?? AudioSources[0];
    }
}
