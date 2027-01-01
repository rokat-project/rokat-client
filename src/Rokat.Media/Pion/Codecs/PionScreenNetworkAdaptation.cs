using System.Diagnostics;

namespace Rokat.Media.Pion.Codecs;

internal sealed record PionScreenFeedback(long ReportAt, long FeedbackAt, int CapKbps, bool VideoActive, bool Congested,
    double? EncodedKbps = null, long KeyframeHeadroomUntil = 0);

/// <summary>Applies transport feedback to the encoder for one period of screen publication demand.</summary>
internal sealed class PionScreenNetworkAdaptation(int configuredKbps, bool room = false)
{
    private long _started;
    private long _lastReport;
    private long _lastFeedback;
    private long _riseSince;
    private int _riseFloor;
    private long _cutSince;
    private int _cutCeiling;
    private long _resizeSince;
    private int _resizeDirection;
    private int _resizeLevel;

    public int BitrateKbps { get; private set; }
    public int NetworkLevel { get; private set; }

    public int GetEncoderBitrate(int pacingKbps, int activeBitrateKbps)
    {
        if (!room) return BitrateKbps;

        // Room feedback varies with audio traffic. Leave a small margin so that a few
        // kbit/s of variation do not trigger a keyframe or reopen the hardware encoder.
        // The pacer uses the exact limit, and any limit below the encoder's rate applies immediately.
        return FitsRoomBudget(pacingKbps, activeBitrateKbps)
            ? activeBitrateKbps
            : Math.Max(1, pacingKbps - RoomMargin(pacingKbps));
    }

    // A rate retained by GetEncoderBitrate at the configured ceiling still represents the full profile.
    internal static bool FitsRoomBudget(int pacingKbps, int activeBitrateKbps) =>
        activeBitrateKbps > 0 && pacingKbps >= activeBitrateKbps &&
        pacingKbps - activeBitrateKbps <= 2 * RoomMargin(pacingKbps);

    private static int RoomMargin(int pacingKbps) => Math.Clamp(pacingKbps / 50, 1, 250);

    // A sustained severe bandwidth limit buys more pixels per frame at half cadence.
    public (int Fps, int ResolutionLevel) GetProfile(int fps) =>
        NetworkLevel >= 2 && fps >= 30 ? (fps / 2, NetworkLevel - 1) : (fps, NetworkLevel);

    public int GetKeyframeSizeLimit(int pacingKbps, PionScreenFeedback? sample, long now)
    {
        if (sample is not { VideoActive: true, Congested: false } ||
            sample.ReportAt <= _started || sample.FeedbackAt <= _started ||
            sample.KeyframeHeadroomUntil <= now || sample.CapKbps < pacingKbps) return 0;

        // Bound the keyframe payload to 100 ms at the current pacing budget.
        return pacingKbps * 100 / 8;
    }

    public void Update(int initialTarget, int motionKbps, PionScreenFeedback? sample, long now)
    {
        if (BitrateKbps == 0)
        {
            _started = now;
            BitrateKbps = initialTarget;
            return;
        }
        // An unchanged downstream REMB is refreshed every three seconds and expires after six.
        var feedbackLifetime = room ? 6 : 2;
        if (sample is null || sample.ReportAt <= Math.Max(_lastReport, _started) ||
            Stopwatch.GetElapsedTime(sample.ReportAt, now).TotalSeconds > 2) return;
        if (_lastReport == 0 || Stopwatch.GetElapsedTime(_lastReport, sample.ReportAt).TotalSeconds > 2.5)
            ClearPending();
        _lastReport = sample.ReportAt;
        if (!sample.VideoActive || sample.CapKbps <= 0 || sample.FeedbackAt <= _started ||
            Stopwatch.GetElapsedTime(sample.FeedbackAt, now).TotalSeconds > feedbackLifetime)
        {
            ClearPending();
            return;
        }
        if (sample.FeedbackAt <= _lastFeedback) return;
        if (_lastFeedback == 0 || Stopwatch.GetElapsedTime(_lastFeedback, sample.FeedbackAt).TotalSeconds > (room ? 6 : 2.5))
            ClearPending();
        _lastFeedback = sample.FeedbackAt;
        var cap = Math.Min(configuredKbps, sample.CapKbps);
        UpdateBitrate(cap, sample.Congested, _lastFeedback, sample.EncodedKbps);
        // A confirmed cut means the old, lighter scene no longer describes the room's bandwidth needs.
        // The pacer already enforces a lower SFU limit while UpdateBitrate waits for sustained saturation.
        var reference = motionKbps > 0 && (!room || BitrateKbps == configuredKbps) ? motionKbps : configuredKbps;
        // A room must also respect the budget relayed by the SFU for its viewers.
        UpdateResolution((room ? Math.Min(cap, BitrateKbps) : BitrateKbps) / (double)reference, sample.Congested, _lastFeedback);
    }

    private void UpdateBitrate(int cap, bool congested, long now, double? encodedKbps = null)
    {
        // Small dips are still enforced by the packet pacer without reconfiguring NVENC.
        if (cap <= BitrateKbps * 0.97 && congested)
        {
            BitrateKbps = cap;
            _cutSince = 0;
        }
        else if (cap <= BitrateKbps * 0.90 && encodedKbps >= cap * 0.95)
        {
            // With clean feedback the encoder can keep its quality ceiling while the scene fits.
            // Cut only after the stream has needed more than the reported budget for two seconds.
            if (_cutSince == 0)
            {
                _cutSince = now;
                _cutCeiling = cap;
            }
            _cutCeiling = Math.Max(_cutCeiling, cap);
            if (Stopwatch.GetElapsedTime(_cutSince, now).TotalSeconds >= 2)
            {
                BitrateKbps = _cutCeiling;
                _cutSince = 0;
            }
        }
        else _cutSince = 0;
        var nearProfile = cap >= configuredKbps * 0.95 && cap >= BitrateKbps * 1.03;
        var meaningfulRise = cap >= BitrateKbps * 1.15 || nearProfile || cap == configuredKbps;
        if (congested || !meaningfulRise || cap <= BitrateKbps)
        {
            _riseSince = 0;
            return;
        }
        if (_riseSince == 0)
        {
            _riseSince = now;
            _riseFloor = cap;
        }
        _riseFloor = Math.Min(_riseFloor, cap);
        if (!(Stopwatch.GetElapsedTime(_riseSince, now).TotalSeconds >= 3)) return;

        BitrateKbps = _riseFloor;
        _riseSince = 0;
    }

    private void UpdateResolution(double relativeBits, bool congested, long now, bool allowReduction = true)
    {
        var lowerQuality = PionScreenResolution.NetworkLevel(relativeBits / 0.90);
        var higherQuality = PionScreenResolution.NetworkLevel(relativeBits / 1.15);
        var desired = allowReduction && lowerQuality > NetworkLevel ? lowerQuality :
            higherQuality < NetworkLevel && !congested ? higherQuality : NetworkLevel;
        var direction = Math.Sign(desired - NetworkLevel);
        if (direction == 0 || direction != _resizeDirection)
        {
            _resizeDirection = direction;
            _resizeSince = now;
            _resizeLevel = desired;
        }
        if (direction == 0) return;
        // Use only the change supported by every sample in this window.
        _resizeLevel = direction > 0 ? Math.Min(_resizeLevel, desired) : Math.Max(_resizeLevel, desired);
        var holdSeconds = direction < 0 ? 7 : congested ? 1 : 2;
        if (!(Stopwatch.GetElapsedTime(_resizeSince, now).TotalSeconds >= holdSeconds)) return;

        NetworkLevel = _resizeLevel;
        _resizeDirection = 0;
    }

    private void ClearPending()
    {
        _cutSince = 0;
        _riseSince = 0;
        _resizeDirection = 0;
    }
}
