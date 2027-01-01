using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Video;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media;
using Rokat.Media.Capture;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Offers independent screen encoding choices within source dimensions and the admitted server ceiling.</summary>
public sealed partial class ScreenEncodingViewModel : ObservableObject
{
    private static readonly int[] SupportedFrameRates = [15, 30, 60];
    private readonly ScreenStreamPreferences _streamPreferences = ScreenStreamPreferences.Load();
    private ScreenSharePreset _maximumScreenPreset = ScreenSharePreset.P4K60;
    private ScreenCaptureSourceInfo? _nativeSize;
    internal event Action? Changed;
    private bool _refreshingStreamSettings;
    private bool _refreshingCodecChoices;
    private (ScreenSharePreset Ceiling, int Width, int Height)? _streamChoiceBounds;
    private ScreenEncoderCapabilities _encoders;
    private bool _forceCpu;

    [ObservableProperty] public partial StreamResolutionChoice? SelectedStreamResolution { get; set; }
    [ObservableProperty] public partial StreamFrameRateChoice? SelectedStreamFrameRate { get; set; }
    [ObservableProperty] public partial StreamBitrateChoice? SelectedStreamBitrate { get; set; }
    [ObservableProperty] public partial StreamCodecChoice? SelectedStreamCodec { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetectingStreamEncoders))]
    public partial IReadOnlyList<StreamCodecChoice> StreamCodecs { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<StreamResolutionChoice> StreamResolutions { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<StreamFrameRateChoice> StreamFrameRates { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<StreamBitrateChoice> StreamBitrates { get; private set; } = [];

    public ScreenShareQualityDto RequestedScreenQuality =>
        CreateScreenQuality(_nativeSize, SelectedStreamCodec?.Codec ?? MediaVideoCodec.Av1);

    public bool IsScreenQualityAllowed => MediaQualityPolicy.IsWithin(RequestedScreenQuality, _maximumScreenPreset);
    public bool IsDetectingStreamEncoders => StreamCodecs.Count == 0;

    public TextValue ScreenQualityHint => TextValue.Format(TextValue.Resource("VideoQualityCeiling"),
        MediaQualityPolicy.GetPreset(_maximumScreenPreset).Name,
        MediaQualityPolicy.GetPreset(_maximumScreenPreset).Quality.BitrateKbps / 1000d);

    public bool IsSourceSizeUnknown => _nativeSize is not { Width: > 0, Height: > 0 };

    public TextValue ScreenQualityDescription => _nativeSize is { Width: > 0, Height: > 0 }
        ? TextValue.Resource("ScreenQualitySummary", RequestedScreenQuality.Width,
            RequestedScreenQuality.Height, RequestedScreenQuality.FramesPerSecond)
        : TextValue.Resource("VideoSourceQualityHint");

    public bool HasScreenQualityConstraint => !TextValue.IsEmpty(ScreenQualityConstraintHint);

    public TextValue ScreenQualityConstraintHint
    {
        get
        {
            if (_nativeSize is not { Width: > 0, Height: > 0 } source ||
                SelectedStreamResolution is not { } resolution || SelectedStreamFrameRate is not { } frameRate)
                return string.Empty;
            var ceiling = MediaQualityPolicy.GetPreset(_maximumScreenPreset).Quality;
            var preferredResolution = _streamPreferences.ResolutionHeight;
            var resolutionLimited = preferredResolution == 0
                ? source.Width > ceiling.Width || source.Height > ceiling.Height
                : resolution.Height != preferredResolution;
            if (!resolutionLimited && frameRate.FramesPerSecond == _streamPreferences.FramesPerSecond)
                return string.Empty;
            return TextValue.Resource("ScreenQualitySavedChoice",
                new StreamResolutionChoice(preferredResolution).Name, _streamPreferences.FramesPerSecond);
        }
    }

    public TextValue BitratePreferenceHint => SelectedStreamBitrate is { } bitrate &&
                                             bitrate.BitrateKbps < _streamPreferences.BitrateKbps
        ? TextValue.Resource("ScreenBitrateSavedChoice",
            new StreamBitrateChoice(_streamPreferences.BitrateKbps).Name)
        : string.Empty;

    public bool HasBitratePreferenceHint => !TextValue.IsEmpty(BitratePreferenceHint);

    public TextValue ScreenQualityError =>
        IsScreenQualityAllowed ? string.Empty : TextValue.Resource("VideoError_MediaQualityExceeded");

    internal void SetStreamEncoders(ScreenEncoderCapabilities encoders)
    {
        _encoders = encoders;
        RefreshCodecChoices();
    }

    private void RefreshCodecChoices()
    {
        _refreshingCodecChoices = true;
        try
        {
            var av1 = new StreamCodecChoice(MediaVideoCodec.Av1, !_forceCpu && _encoders.Av1Hardware,
                IsCpuForced: _forceCpu);
            var h264 = new StreamCodecChoice(MediaVideoCodec.H264, !_forceCpu && _encoders.H264Hardware,
                IsCpuForced: _forceCpu);
            var automatic = _encoders.PreferredCodec == MediaVideoCodec.Av1 ? av1 : h264;
            StreamCodecs = [automatic with { IsAutomatic = true }, av1, h264];
            SelectSavedCodecChoice();
        }
        finally
        {
            _refreshingCodecChoices = false;
        }
        ScreenQualityEdited();
    }

    internal void SelectDefaultCodec()
    {
        _refreshingCodecChoices = true;
        try
        {
            SelectSavedCodecChoice();
        }
        finally
        {
            _refreshingCodecChoices = false;
        }
        ScreenQualityEdited();
    }

    private void SelectSavedCodecChoice()
    {
        var explicitChoice = Enum.TryParse<MediaVideoCodec>(_streamPreferences.ManualCodec, out var codec)
            ? StreamCodecs.FirstOrDefault(choice => !choice.IsAutomatic && choice.Codec == codec)
            : null;
        SelectedStreamCodec = explicitChoice ?? StreamCodecs.FirstOrDefault(choice => choice.IsAutomatic);
    }

    partial void OnSelectedStreamCodecChanged(StreamCodecChoice? value)
    {
        if (_refreshingCodecChoices || value is null || !StreamCodecs.Contains(value)) return;
        var codec = value.IsAutomatic ? null : value.Codec.ToString();
        if (_streamPreferences.ManualCodec != codec)
        {
            _streamPreferences.ManualCodec = codec;
            _streamPreferences.Save();
        }
        ScreenQualityEdited();
    }

    internal ScreenShareQualityDto CreateScreenQuality(ScreenCaptureSourceInfo? source, MediaVideoCodec codec)
    {
        // A temporary source/room limit changes the effective choice, not the saved quality.
        return ScreenStreamSettingsPolicy.CreateQuality(
            source?.Width ?? 1920, source?.Height ?? 1080, _streamPreferences.ResolutionHeight,
            _streamPreferences.FramesPerSecond, _streamPreferences.BitrateKbps,
            _maximumScreenPreset, codec, _forceCpu ? default : _encoders);
    }

    internal void UpdateBounds(ScreenSharePreset maximum, ScreenCaptureSourceInfo? nativeSize, bool forceCpu)
    {
        var forceCpuChanged = _forceCpu != forceCpu;
        _forceCpu = forceCpu;
        _maximumScreenPreset = maximum;
        _nativeSize = nativeSize;
        var ceiling = MediaQualityPolicy.GetPreset(_maximumScreenPreset).Quality;
        var bounds = (_maximumScreenPreset, _nativeSize?.Width ?? 0, _nativeSize?.Height ?? 0);
        if (_streamChoiceBounds != bounds)
        {
            _streamChoiceBounds = bounds;
            _refreshingStreamSettings = true;
            try
            {
                StreamResolutions = BuildResolutionChoices(ceiling);
                SelectedStreamResolution = SelectEffectiveResolution(ceiling);
                StreamFrameRates = [.. SupportedFrameRates.Where(value => value <= ceiling.FramesPerSecond)
                    .Select(value => new StreamFrameRateChoice(value))];
                SelectedStreamFrameRate = StreamFrameRates.LastOrDefault(choice =>
                    choice.FramesPerSecond <= _streamPreferences.FramesPerSecond) ?? StreamFrameRates[0];
                StreamBitrates = [new(0), .. ScreenStreamSettingsPolicy.ManualBitratesKbps
                    .Where(value => value <= ceiling.BitrateKbps).Select(value => new StreamBitrateChoice(value))];
                SelectedStreamBitrate = StreamBitrates.LastOrDefault(choice =>
                    choice.BitrateKbps <= _streamPreferences.BitrateKbps) ?? StreamBitrates[0];
            }
            finally
            {
                _refreshingStreamSettings = false;
            }
        }

        if (forceCpuChanged && !IsDetectingStreamEncoders)
            RefreshCodecChoices();
        else
            ScreenQualityEdited();
    }

    private IReadOnlyList<StreamResolutionChoice> BuildResolutionChoices(ScreenShareQualityDto ceiling)
    {
        var heights = ScreenStreamSettingsPolicy.ResolutionHeights
            .Where(height => ScreenStreamSettingsPolicy.ResolutionFits(height, ceiling, _nativeSize));
        if (_nativeSize is not { Width: > 0, Height: > 0 } source)
            return [.. heights.Select(height => new StreamResolutionChoice(height)), new(0)];

        // Labels denote unique fitted pixel dimensions, not multiple ways of asking for the same image.
        var choices = heights.Append(0).Select(height =>
        {
            var (width, outputHeight) = ScreenStreamSettingsPolicy.FitDimensions(
                source.Width, source.Height, height, ceiling);
            return new StreamResolutionChoice(height, width, outputHeight)
            {
                IsOriginalSize = width == source.Width && outputHeight == source.Height
            };
        });
        return [.. choices.GroupBy(choice => (choice.Width, choice.OutputHeight)).Select(group =>
            group.FirstOrDefault(choice => choice.Height != 0 && choice.Height == choice.OutputHeight)
            ?? group.FirstOrDefault(choice => choice.Height == 0) ?? group.First())];
    }

    private StreamResolutionChoice SelectEffectiveResolution(ScreenShareQualityDto ceiling)
    {
        var height = _streamPreferences.ResolutionHeight;
        if (_nativeSize is { Width: > 0, Height: > 0 } source)
        {
            var (width, outputHeight) = ScreenStreamSettingsPolicy.FitDimensions(
                source.Width, source.Height, height, ceiling);
            if (StreamResolutions.FirstOrDefault(choice =>
                    choice.Width == width && choice.OutputHeight == outputHeight) is { } effective)
                return effective;
        }

        return StreamResolutions.FirstOrDefault(choice => choice.Height == height)
               ?? StreamResolutions.LastOrDefault(choice => choice.Height > 0 && choice.Height <= height)
               ?? StreamResolutions[0];
    }

    private void ScreenQualityEdited()
    {
        OnPropertyChanged(nameof(RequestedScreenQuality));
        OnPropertyChanged(nameof(IsScreenQualityAllowed));
        OnPropertyChanged(nameof(ScreenQualityDescription));
        OnPropertyChanged(nameof(ScreenQualityHint));
        OnPropertyChanged(nameof(ScreenQualityConstraintHint));
        OnPropertyChanged(nameof(HasScreenQualityConstraint));
        OnPropertyChanged(nameof(IsSourceSizeUnknown));
        OnPropertyChanged(nameof(BitratePreferenceHint));
        OnPropertyChanged(nameof(HasBitratePreferenceHint));
        OnPropertyChanged(nameof(ScreenQualityError));
        Changed?.Invoke();
    }

    private void StreamSettingEdited(Action<ScreenStreamPreferences> apply)
    {
        if (_refreshingStreamSettings) return;
        apply(_streamPreferences);
        _streamPreferences.Save();
        ScreenQualityEdited();
    }

    partial void OnSelectedStreamResolutionChanged(StreamResolutionChoice? value)
    {
        if (value is not null && StreamResolutions.Contains(value) && value.Height != _streamPreferences.ResolutionHeight)
            StreamSettingEdited(p => p.ResolutionHeight = value.Height);
    }

    partial void OnSelectedStreamFrameRateChanged(StreamFrameRateChoice? value)
    {
        if (value is not null && StreamFrameRates.Contains(value) &&
            value.FramesPerSecond != _streamPreferences.FramesPerSecond)
            StreamSettingEdited(p => p.FramesPerSecond = value.FramesPerSecond);
    }

    partial void OnSelectedStreamBitrateChanged(StreamBitrateChoice? value)
    {
        if (value is not null && StreamBitrates.Contains(value) && value.BitrateKbps != _streamPreferences.BitrateKbps)
            StreamSettingEdited(p => p.BitrateKbps = value.BitrateKbps);
    }
}
