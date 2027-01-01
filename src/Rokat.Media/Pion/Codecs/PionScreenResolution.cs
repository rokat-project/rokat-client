using System.Diagnostics;

namespace Rokat.Media.Pion.Codecs;

/// <summary>Fits screen frames to the available bits per frame and the measured encoder time budget.</summary>
internal sealed class PionScreenResolution
{
    private const int MinimumFrameBudgetFps = 25;
    private static ReadOnlySpan<double> Scales => [1, 0.75, 0.5, 0.375, 0.25];
    private int _loadLevel;
    private int _overBudget;
    private int _underBudget;
    private int _cpuFrameRate;
    private (int Fps, int Level)? _beforeTrial;
    private int _trialWindows;
    private int _cooldownWindows;
    private int _observedNetworkLevel;
    private int _networkFps;
    private long _windowStarted;
    private double _workSeconds;
    private int _frames;
    private int _frameBudgetFps;
    private double _frameBudgetScale = 1;
    private long _lastBudgetRejection;
    private int _consecutiveBudgetRejections;
    private long _budgetTrialStarted;
    private int _budgetTrialFrames;
    public int NetworkResolutionLevel { get; set; }
    public bool UsesFrameBudgetCadence => _frameBudgetFps > 0;

    public enum FrameBudgetAdjustment
    {
        None,
        LowerFps,
        LowerResolution
    }

    public int GetFrameRate(int networkFps)
    {
        _networkFps = networkFps;
        var fps = Math.Min(networkFps, _cpuFrameRate == 0 ? networkFps : _cpuFrameRate);
        return UsesFrameBudgetCadence ? Math.Min(fps, _frameBudgetFps) : fps;
    }

    public int GetLibaomFrameRate(int targetFps, int profileFps) =>
        UsesFrameBudgetCadence ? Math.Max(targetFps, MinimumFrameBudgetFps) : profileFps;

    public (int Width, int Height) GetCaptureCeiling(MediaVideoFormat format) =>
        Get(format, format.Width, format.Height);

    public (int Width, int Height) Get(MediaVideoFormat format, int captureWidth, int captureHeight)
    {
        var level = Math.Max(_loadLevel, NetworkResolutionLevel);
        var adaptedScale = Math.Max(Scales[level], 360d / Math.Min(format.Width, format.Height));
        adaptedScale = Math.Min(adaptedScale, _frameBudgetScale);
        // Preserve the published canvas aspect ratio without encoding enlarged window pixels.
        var sourceScale = Math.Max((double)captureWidth / format.Width, (double)captureHeight / format.Height);
        var scale = Math.Min(adaptedScale, sourceScale);
        return scale >= 1
            ? (format.Width, format.Height)
            : (EvenDimension(format.Width, scale), EvenDimension(format.Height, scale));
    }

    private static int EvenDimension(int limit, double scale) =>
        limit == 1 ? 1 : Math.Max(2, (int)Math.Round(limit * scale) & ~1);

    public FrameBudgetAdjustment RejectFrameSize(MediaVideoFormat format, (int Width, int Height) rejected,
        int encoderFps, int targetFps, long now, bool openH264)
    {
        _budgetTrialStarted = now;
        _budgetTrialFrames = 0;
        var shouldReduce = openH264
            ? ++_consecutiveBudgetRejections >= 3
            : _lastBudgetRejection != 0 &&
              Stopwatch.GetElapsedTime(_lastBudgetRejection, now) <= TimeSpan.FromSeconds(1);
        _lastBudgetRejection = now;
        if (!shouldReduce) return FrameBudgetAdjustment.None;

        _lastBudgetRejection = 0;
        _consecutiveBudgetRejections = 0;
        // The 120 ms payload budget leaves time for pacing on both legs of a 250 ms SFU relay.
        var slower = encoderFps switch
        {
            > 45 => 45,
            > 30 => 30,
            > MinimumFrameBudgetFps => MinimumFrameBudgetFps,
            _ => 0
        };
        if (slower != 0)
        {
            _frameBudgetFps = Math.Clamp(targetFps, MinimumFrameBudgetFps, slower);
            return FrameBudgetAdjustment.LowerFps;
        }

        var actualScale = Math.Min((double)rejected.Width / format.Width, (double)rejected.Height / format.Height);
        var minimumScale = Math.Min(1d, 16d / Math.Min(format.Width, format.Height));
        _frameBudgetScale = Math.Clamp(actualScale * 0.75, minimumScale, 1);
        return FrameBudgetAdjustment.LowerResolution;
    }

    public void ObserveWithinFrameBudget(int profileFps, long now, bool repeated, bool forcedKeyframe, bool openH264)
    {
        _consecutiveBudgetRejections = 0;
        if (forcedKeyframe || (_frameBudgetScale >= 1 && !UsesFrameBudgetCadence)) return;
        _budgetTrialFrames++;
        // An unchanged desktop may only emit a maintenance frame once a second.
        if ((!repeated && _budgetTrialFrames < 120) ||
            Stopwatch.GetElapsedTime(_budgetTrialStarted, now) < TimeSpan.FromSeconds(openH264 ? 30 : 10)) return;

        if (_frameBudgetScale < 1)
            _frameBudgetScale = Math.Min(1d, _frameBudgetScale / 0.75);
        else
        {
            var faster = Math.Min(profileFps,
                _frameBudgetFps switch
                {
                    < MinimumFrameBudgetFps => MinimumFrameBudgetFps,
                    < 30 => 30,
                    < 45 => 45,
                    _ => profileFps
                });
            if (faster > _networkFps) return;

            // Retain the budget cadence until the CPU policy confirms the profile rate.
            var confirmedCpuFps = _beforeTrial?.Fps ?? _cpuFrameRate;
            var restored = faster == profileFps && (confirmedCpuFps == 0 || confirmedCpuFps >= profileFps);
            if (!restored && faster == _frameBudgetFps) return;
            _frameBudgetFps = restored ? 0 : faster;
        }

        _budgetTrialStarted = now;
        _budgetTrialFrames = 0;
    }

    public void Observe(MediaVideoFormat format, int fps, long started, long ended)
    {
        if (_windowStarted == 0 || Stopwatch.GetElapsedTime(_windowStarted, started).TotalSeconds > 2)
            ResetWindow(started);
        _workSeconds += Stopwatch.GetElapsedTime(started, ended).TotalSeconds;
        _frames++;
        var seconds = Stopwatch.GetElapsedTime(_windowStarted, ended).TotalSeconds;
        if (seconds < 1) return;

        var cost = _workSeconds * fps / _frames;
        // Static refreshes and keyframes are excluded by the caller. A very slow encoder can
        // still prove overload with just a few frames if it worked for half the window.
        var motion = _frames / seconds >= Math.Max(0.75, fps / 4d);
        var overloaded = cost > 0.90 && (motion || _workSeconds >= 0.5 * seconds);
        _windowStarted = ended;
        _workSeconds = 0;
        _frames = 0;

        if (_observedNetworkLevel != NetworkResolutionLevel)
        {
            if (_beforeTrial.HasValue) FinishTrial(restore: true);
            _observedNetworkLevel = NetworkResolutionLevel;
            _underBudget = _overBudget = 0;
        }

        _overBudget = overloaded ? _overBudget + 1 : 0;
        if (_beforeTrial is { } previous)
        {
            if (previous.Fps != _cpuFrameRate && fps < _cpuFrameRate)
            {
                FinishTrial(restore: true);
                return;
            }

            _underBudget = motion && cost <= 0.90 ? _underBudget + 1 : 0;
            if (motion || overloaded) _trialWindows++;
            if (_underBudget >= 3) FinishTrial(restore: false);
            else if (_overBudget >= 2 || _trialWindows >= 6) FinishTrial(restore: true);
            return;
        }

        if (_overBudget >= 2)
        {
            var level = Math.Max(_loadLevel, NetworkResolutionLevel);
            var canReduceResolution = level + 1 < Scales.Length && Math.Min(format.Width, format.Height) * Scales[level] > 360;
            switch (fps)
            {
                case 60 when format.FramesPerSecond == 60 && cost * 45 / fps <= 0.90:
                    _cpuFrameRate = 45;
                    break;
                case 45 when format.FramesPerSecond == 60:
                    _cpuFrameRate = 30;
                    break;
                case 30 when format.FramesPerSecond == 60 && _cpuFrameRate == fps && _networkFps > fps &&
                                  level == _loadLevel && Scales[level] > 0.5 && _frameBudgetScale >= 1 &&
                                  canReduceResolution:
                    _loadLevel = level + 1;
                    break;
                case > 15:
                    _cpuFrameRate = Math.Max(15, fps / 2);
                    break;
                default:
                    if (canReduceResolution) _loadLevel = level + 1;
                    break;
            }
            _overBudget = _underBudget = 0;
            return;
        }

        if (!motion || cost >= 0.70)
        {
            _underBudget = 0;
            return;
        }
        if (_cooldownWindows > 0)
        {
            _cooldownWindows--;
            return;
        }
        if (++_underBudget < 5) return;
        _underBudget = 0;

        var setting = (_cpuFrameRate, _loadLevel);
        if (_loadLevel > NetworkResolutionLevel)
            _loadLevel--; // Try the actual larger canvas. Its cost need not scale with pixel count.
        else
        {
            if (_cpuFrameRate == 0) return;
            var profileFps = format.FramesPerSecond!.Value;
            var faster = profileFps == 60 && _cpuFrameRate == 30 ? 45 : Math.Min(profileFps, _cpuFrameRate * 2);
            if (faster <= fps || faster > _networkFps || cost * faster / fps > 0.90) return;
            _cpuFrameRate = faster;
        }
        _beforeTrial = setting;
        _trialWindows = 0;
    }

    public void ResetWindow(long now)
    {
        _windowStarted = now;
        _workSeconds = 0;
        _frames = _overBudget = _underBudget = _trialWindows = 0;
    }

    private void FinishTrial(bool restore)
    {
        if (restore && _beforeTrial is { } previous)
            (_cpuFrameRate, _loadLevel) = previous;
        _beforeTrial = null;
        _cooldownWindows = restore ? 6 : 4;
        _trialWindows = _overBudget = _underBudget = 0;
    }

    internal static int NetworkLevel(double relativeBits) =>
        relativeBits switch { < 0.10 => 4, < 0.20 => 3, < 0.32 => 2, < 0.50 => 1, _ => 0 };
}
