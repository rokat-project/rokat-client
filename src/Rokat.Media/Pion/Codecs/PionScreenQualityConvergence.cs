namespace Rokat.Media.Pion.Codecs;

/// <summary>Paces unchanged screen pixels using the quantizer reported by the screen encoder.</summary>
internal sealed class PionScreenQualityConvergence(MediaVideoCodec codec)
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InitialRefinementTime = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UnconvergedInterval = TimeSpan.FromMilliseconds(500);
    private const int Av1StaticQindexThreshold = 60;
    private const double Av1DynamicQindexThreshold = Av1StaticQindexThreshold + 255 * 0.06;
    // Use libwebrtc's low H.264 QP threshold for repeated screen frames.
    private const int H264StaticQpThreshold = 24;
    private const int RecentWindowLength = 6;
    private const int PastWindowLength = 6;
    private readonly bool _isH264 = codec == MediaVideoCodec.H264;
    private readonly Queue<int> _refreshQp = new(RecentWindowLength + PastWindowLength);
    private bool _converged;
    private bool _hasQuantizer;
    private bool _lastWasKeyframe;
    private TimeSpan _lastEncoded;
    private TimeSpan _refiningSince;

    public bool ShouldEncode(TimeSpan timestamp, bool repeated, bool forceKeyframe)
    {
        if (!repeated || forceKeyframe || timestamp < _lastEncoded)
        {
            RestartRefinement(timestamp);
            return true;
        }

        // Always send the first refinement after an independent frame.
        if (_lastWasKeyframe) return true;
        if (_converged) return timestamp - _lastEncoded >= IdleInterval;
        if ((_isH264 || !_hasQuantizer) && timestamp - _refiningSince >= InitialRefinementTime)
            return timestamp - _lastEncoded >= UnconvergedInterval;
        return true;
    }

    public void ObserveEncoded(TimeSpan timestamp, int quantizer, bool repeated, bool isKeyframe)
    {
        if (isKeyframe) RestartRefinement(timestamp);
        _lastEncoded = timestamp;
        _lastWasKeyframe = isKeyframe;
        if (_isH264)
        {
            _converged = repeated && !isKeyframe && quantizer is >= 0 and <= H264StaticQpThreshold;
            return;
        }

        _hasQuantizer = quantizer is >= 0 and <= byte.MaxValue;
        if (!_hasQuantizer)
        {
            _refreshQp.Clear();
            _converged = false;
            return;
        }

        if (quantizer <= Av1StaticQindexThreshold)
        {
            _converged = true;
            return;
        }

        if (!repeated || isKeyframe)
        {
            return;
        }

        if (_converged) return;

        if (_refreshQp.Count == RecentWindowLength + PastWindowLength)
            _refreshQp.Dequeue();
        _refreshQp.Enqueue(quantizer);
        if (_refreshQp.Count <= RecentWindowLength) return;

        var pastCount = _refreshQp.Count - RecentWindowLength;
        var pastTotal = 0;
        var recentTotal = 0;
        var index = 0;
        foreach (var sample in _refreshQp)
        {
            if (index++ < pastCount)
                pastTotal += sample;
            else
                recentTotal += sample;
        }

        var pastAverage = (double)pastTotal / pastCount;
        var recentAverage = (double)recentTotal / RecentWindowLength;
        _converged = pastAverage <= Av1DynamicQindexThreshold && pastAverage <= recentAverage;
    }

    public void RestartRefinement(TimeSpan timestamp)
    {
        _refiningSince = timestamp;
        _hasQuantizer = false;
        _refreshQp.Clear();
        _converged = false;
    }
}
