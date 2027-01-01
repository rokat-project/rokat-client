using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Avalonia;
using LiveChartsCore.SkiaSharpView.Painting;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Charts;
using Rokat.Desktop.Services.Images;
using SkiaSharp;

namespace Rokat.Desktop.Controls.Charts;

/// <summary>Renders shared column histories while preserving real measurements, gaps and diagnostic interactions.</summary>
public sealed partial class MetricChart : UserControl
{
    private static readonly Lazy<SKTypeface> ChartTypeface = new(() =>
    {
        using var stream = AssetLoader.Open(new Uri("avares://Rokat.Desktop/Assets/Fonts/Geist/Geist-Regular.ttf"));
        return SKTypeface.FromStream(stream);
    });

    // LiveCharts owns the shared font globally; individual repaint tasks must not dispose it.
    private static SKTypeface Typeface => ChartTypeface.Value;

    private static readonly Lazy<bool> ChartConfiguration = new(() =>
    {
        LiveCharts.Configure(settings => settings
            .AddSkiaSharp()
            .AddDefaultMappers()
            .AddDefaultTheme()
            .HasTextSettings(new TextSettings { DefaultTypeface = Typeface }));
        return true;
    });

    public static readonly StyledProperty<MetricHistory?> HistoryProperty =
        AvaloniaProperty.Register<MetricChart, MetricHistory?>(nameof(History));

    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<MetricChart, bool>(nameof(Compact));

    public static readonly StyledProperty<bool> FollowLatestProperty =
        AvaloniaProperty.Register<MetricChart, bool>(nameof(FollowLatest));

    public static readonly StyledProperty<bool> CompactShowCurrentValuesProperty =
        AvaloniaProperty.Register<MetricChart, bool>(nameof(CompactShowCurrentValues));

    public static readonly StyledProperty<bool> CompactShowHeaderProperty =
        AvaloniaProperty.Register<MetricChart, bool>(nameof(CompactShowHeader));

    public static readonly StyledProperty<string?> CompactTitleProperty =
        AvaloniaProperty.Register<MetricChart, string?>(nameof(CompactTitle));

    public static readonly StyledProperty<double> CompactWindowSecondsProperty =
        AvaloniaProperty.Register<MetricChart, double>(nameof(CompactWindowSeconds));

    public static readonly StyledProperty<bool> ShowStatusProperty =
        AvaloniaProperty.Register<MetricChart, bool>(nameof(ShowStatus), true);

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(SecondaryBrush));

    public static readonly StyledProperty<IBrush?> MutedBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(MutedBrush));

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(GridBrush));

    public static readonly StyledProperty<IBrush?> SurfaceBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(SurfaceBrush));

    public static readonly StyledProperty<IBrush?> WarningBrushProperty =
        AvaloniaProperty.Register<MetricChart, IBrush?>(nameof(WarningBrush));

    private readonly CartesianChart _chart = CreateChart();

    private static CartesianChart CreateChart()
    {
        // Styles register MetricChart properties during startup. Configure the renderer
        // and load its font only when the first actual chart is constructed.
        _ = ChartConfiguration.Value;
        return new CartesianChart { Background = Brushes.Transparent };
    }

    private readonly TextBlock _title = new()
    { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };

    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private readonly TextBlock _empty = new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly WrapPanel _legend = new() { Orientation = Orientation.Horizontal };
    private readonly ToggleButton _pause = new();
    private readonly TextBlock _period = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _start = new();
    private readonly TextBlock _end = new() { HorizontalAlignment = HorizontalAlignment.Right };

    private readonly Grid _footer = new()
    { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };

    private readonly Grid _header = new()
    { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };

    private readonly Grid _layout = new()
    { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"), RowSpacing = 6 };

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ImageViewportObserver? _viewportObserver;
    private MetricHistory? _renderedHistory;
    private long _version = -1;
    private bool _dirty = true;
    private bool _pauseChanged;
    private bool _endCaptionIsNow;
    private MetricSnapshot? _lastSnapshot;
    private IReadOnlyDictionary<double, double>? _measurementTimes;
    private double _sampleInterval = 1000;
    private bool _showZoomedSamples;

    public MetricHistory? History
    {
        get => GetValue(HistoryProperty);
        set => SetValue(HistoryProperty, value);
    }

    public bool FollowLatest
    {
        get => GetValue(FollowLatestProperty);
        set => SetValue(FollowLatestProperty, value);
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool ShowStatus
    {
        get => GetValue(ShowStatusProperty);
        set => SetValue(ShowStatusProperty, value);
    }

    public bool CompactShowCurrentValues
    {
        get => GetValue(CompactShowCurrentValuesProperty);
        set => SetValue(CompactShowCurrentValuesProperty, value);
    }

    public bool CompactShowHeader
    {
        get => GetValue(CompactShowHeaderProperty);
        set => SetValue(CompactShowHeaderProperty, value);
    }

    public string? CompactTitle
    {
        get => GetValue(CompactTitleProperty);
        set => SetValue(CompactTitleProperty, value);
    }

    public double CompactWindowSeconds
    {
        get => GetValue(CompactWindowSecondsProperty);
        set => SetValue(CompactWindowSecondsProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IBrush? SecondaryBrush
    {
        get => GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    public IBrush? MutedBrush
    {
        get => GetValue(MutedBrushProperty);
        set => SetValue(MutedBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? SurfaceBrush
    {
        get => GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    public IBrush? WarningBrush
    {
        get => GetValue(WarningBrushProperty);
        set => SetValue(WarningBrushProperty, value);
    }

    public MetricChart()
    {
        _header.Children.Add(_title);
        Grid.SetColumn(_period, 1);
        _header.Children.Add(_period);
        Grid.SetColumn(_pause, 2);
        _header.Children.Add(_pause);
        _pause.Classes.Add("quiet");
        _pause.Click += (_, _) =>
        {
            _pauseChanged = true;
            Refresh();
        };
        _layout.Children.Add(_header);
        Grid.SetRow(_legend, 1);
        _layout.Children.Add(_legend);
        Grid.SetRow(_chart, 2);
        _layout.Children.Add(_chart);
        Grid.SetRow(_empty, 2);
        _layout.Children.Add(_empty);
        _footer.Children.Add(_start);
        Grid.SetColumn(_end, 1);
        _footer.Children.Add(_end);
        Grid.SetRow(_footer, 3);
        _layout.Children.Add(_footer);
        Grid.SetRow(_status, 4);
        _layout.Children.Add(_status);
        Content = _layout;
        _timer.Tick += (_, _) => Refresh();
        _chart.DataPointerDown += (_, points) =>
        {
            if (History is not { Bars: true } history) return;
            var point = points.FirstOrDefault();
            if (point is not null) history.CategorySelected?.Invoke((int)Math.Round(point.Coordinate.SecondaryValue));
        };
        AttachedToVisualTree += (_, _) =>
        {
            Strings.CultureMessenger.Register<MetricChart, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.OnCultureChanged());
            UiMotion.AnimationSettingsChanged += InvalidateChart;
            _dirty = true;
            _viewportObserver ??= new ImageViewportObserver(this, OnViewportVisibilityChanged);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _viewportObserver?.Dispose();
            _viewportObserver = null;
            _timer.Stop();
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            UiMotion.AnimationSettingsChanged -= InvalidateChart;
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property.OwnerType == typeof(MetricChart) || change.Property == FontSizeProperty ||
            change.Property == FontFamilyProperty || change.Property == BoundsProperty) _dirty = true;
        // The timer samples a running series. A new selection must replace the previous series immediately.
        if (change.Property == HistoryProperty && _timer.IsEnabled) Refresh();
    }

    private void OnCultureChanged()
    {
        InvalidateChart();
    }

    private void InvalidateChart()
    {
        _dirty = true;
    }

    private void OnViewportVisibilityChanged(bool visible)
    {
        if (!visible)
        {
            _timer.Stop();
            return;
        }

        _timer.Start();
        Refresh();
    }

    private void Refresh()
    {
        if (!IsEffectivelyVisible ||
            TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized }) return;
        var history = History;
        var historyChanged = !ReferenceEquals(history, _renderedHistory);
        if (historyChanged)
        {
            _pause.IsChecked = false;
            _lastSnapshot = null;
        }

        var maxColumns = Math.Max(6, (int)((Bounds.Width - FontSize * 7) / 18));
        var showZoomedSamples = !_dirty && history is { ColumnAggregation: not MetricColumnAggregation.None } &&
                                _lastSnapshot?.Samples.Length > maxColumns && IsZoomedForDetails(maxColumns);
        if (!_dirty && !_pauseChanged && showZoomedSamples == _showZoomedSamples &&
            (_pause.IsChecked == true || ReferenceEquals(history, _renderedHistory) && (history?.Version ?? -1) == _version))
        {
            if (_lastSnapshot?.Samples is { Length: > 0 } samples) UpdateEndCaption(samples[^1].X);
            return;
        }

        var rebuild = _dirty || historyChanged;
        var previousSampleCount = _lastSnapshot?.Samples.Length ?? 0;
        _dirty = false;
        _pauseChanged = false;
        _renderedHistory = history;
        var snapshot = _pause.IsChecked == true ? _lastSnapshot : history?.Snapshot();
        _lastSnapshot = snapshot;
        _version = snapshot?.Version ?? -1;
        _header.IsVisible = !Compact || CompactShowHeader;
        // Compact history has a fixed window. Diagnostics use their actual time axis, including zoom.
        _period.HorizontalAlignment = HorizontalAlignment.Right;
        _pause.IsVisible = !Compact && history?.Bars != true;
        _period.IsVisible = Compact && history?.Bars != true;
        _pause.Content = Strings.Get(_pause.IsChecked == true ? "UiResume" : "UiPause");
        ToolTip.SetTip(_pause, Strings.Get("ChartPauseHint"));
        _layout.RowSpacing = Compact ? 0 : 6;
        _chart.MinHeight = Compact ? CompactShowHeader || CompactShowCurrentValues ? 64 : 0 : 128;
        _legend.IsVisible = !Compact || CompactShowCurrentValues;
        _legend.Margin = Compact ? new Thickness(0, 0, 0, 6) : default;
        _status.Margin = Compact ? new Thickness(0, 6, 0, 0) : default;
        _title.Text = Compact && !string.IsNullOrWhiteSpace(CompactTitle) ? CompactTitle
            : history is null ? "" : Text(history.Title);
        _title.Foreground = Foreground;
        _status.Foreground = MutedBrush;
        var secondarySize = this.TryFindResource("RokatSecondaryFontSize", out var size) && size is double number
            ? number
            : FontSize * 12 / 14;
        _status.FontSize = _empty.FontSize = _period.FontSize = _start.FontSize = _end.FontSize = secondarySize;
        _period.Foreground = _start.Foreground = _end.Foreground = MutedBrush;
        var window = history is null
            ? TimeSpan.Zero
            : Compact && CompactWindowSeconds > 0
                ? TimeSpan.FromSeconds(Math.Min(CompactWindowSeconds, history.Window.TotalSeconds))
                : history.Window;
        _period.Text = string.Format(Strings.Culture, Strings.Get("ChartWindowLabel"),
            MetricValueFormatter.FormatDuration(window));
        var visibleSince = Compact && snapshot?.Samples.LastOrDefault() is { } last
            ? last.X - window.TotalMilliseconds
            : double.NegativeInfinity;
        var hasData = snapshot?.Samples.Any(sample => sample.X >= visibleSince &&
                                                      sample.Values.Any(value => value is not null)) == true;
        _empty.Text = Strings.Get("ChartNoData");
        _empty.Foreground = MutedBrush;
        _empty.IsVisible = !hasData;
        _chart.IsVisible = hasData;
        _footer.IsVisible = Compact && history?.Bars != true && hasData;
        _status.IsVisible = hasData && (Compact ? CompactShowCurrentValues : ShowStatus);
        _status.Text = !hasData
            ? Strings.Get("ChartNoData")
            : history!.Bars
                ? Strings.Get("ChartCategoryHint")
                : Strings.Get("ChartHistoryHint");
        _chart.AnimationsSpeed = !historyChanged && UiMotion.IsEnabled && !Compact && !FollowLatest
            ? TimeSpan.FromMilliseconds(120)
            : TimeSpan.Zero;
        _chart.TooltipPosition = TooltipPosition.Top;
        _chart.TooltipTextSize = FontSize;
        _chart.TooltipTextPaint = Paint(Foreground);
        _chart.TooltipBackgroundPaint = Paint(SurfaceBrush);
        _chart.LegendPosition = LegendPosition.Hidden;
        _chart.ZoomMode = Compact || history?.Bars == true || (FollowLatest && _pause.IsChecked != true)
            ? ZoomAndPanMode.None
            : ZoomAndPanMode.X;
        if (rebuild) _legend.Children.Clear();
        if (history is null || snapshot is null)
        {
            _endCaptionIsNow = false;
            _chart.Series = (ISeries[])[];
            return;
        }

        var sampleInterval = !history.Bars || history.HighlightLabel is not null ? SampleInterval(snapshot) : 1000;
        _sampleInterval = sampleInterval;
        _showZoomedSamples = showZoomedSamples;
        var grouped = !showZoomedSamples && history is { Bars: false, Series.Length: 1 }
            ? GroupColumns(snapshot.Samples, history.ColumnAggregation, sampleInterval, maxColumns)
            : null;
        _measurementTimes = grouped?.MeasurementTimes;
        if (grouped is not null)
            _status.Text = Strings.Get(history.ColumnAggregation == MetricColumnAggregation.Minimum
                ? "ChartGroupedMinimumHint"
                : "ChartGroupedMaximumHint");
        _start.Text = "−" + MetricValueFormatter.FormatDuration(window);
        if (snapshot.Samples is { Length: > 0 } captionSamples)
            UpdateEndCaption(captionSamples[^1].X, force: true);
        else
            _end.Text = string.Empty;

        if (Compact && CompactShowCurrentValues)
        {
            var latest = snapshot.Samples.LastOrDefault();
            var time = latest is null
                ? ""
                : DateTimeOffset.FromUnixTimeMilliseconds((long)latest.X)
                    .ToLocalTime().ToString("HH:mm:ss", Strings.Culture);
            var missing = latest is null || latest.Values.All(value => value is null);
            // Treat samples at the dBFS display floor as measured values.
            var atFloor = !missing && history.Unit == ChartUnit.Decibels &&
                          latest!.Values.All(value => value is { } sampleNumber && sampleNumber <= history.Minimum);
            _status.Text = missing ? Strings.Get("AudioDesignHistoryGap")
                : atFloor ? string.Format(Strings.Culture, Strings.Get("AudioDesignHistoryAtFloor"),
                    MetricValueFormatter.Format(history.Minimum, history.Unit), time)
                : string.Format(Strings.Culture, Strings.Get("AudioDesignHistoryUpdated"), time);
        }

        UpdateSeries(rebuild, history, snapshot, secondarySize, grouped?.Samples ?? snapshot.Samples);
        UpdateAxes(rebuild, history, secondarySize, snapshot, grouped?.Interval ?? sampleInterval, window,
            previousSampleCount);

        var sections = new List<RectangularSection>();
        if (history.HighlightLabel is { } highlight)
        {
            for (var index = 0; index < snapshot.Samples.Length; index++)
            {
                var (first, _, highlighted) = snapshot.Samples[index];
                if (!highlighted) continue;
                // One speech interval owns one fill; overlapping sample fills produced dark vertical stripes.
                while (index + 1 < snapshot.Samples.Length && snapshot.Samples[index + 1].Highlighted &&
                       snapshot.Samples[index + 1].X - snapshot.Samples[index].X <= sampleInterval * 1.5)
                    index++;
                var speechEnd = snapshot.Samples[index].X;
                var color = (AccentBrush as ISolidColorBrush)?.Color ?? Colors.Gray;
                sections.Add(new RectangularSection
                {
                    Xi = first - sampleInterval / 2,
                    Xj = speechEnd + sampleInterval / 2,
                    Fill = new SolidColorPaint(new SKColor(color.R, color.G, color.B, 18)),
                    Stroke = null
                });
            }

            if (rebuild)
                _legend.Children.Add(new TextBlock
                { Text = "▧ " + Text(highlight), FontSize = secondarySize, Foreground = MutedBrush });
        }

        _chart.Sections = sections;
    }

    private static double RoundedStep(double value)
    {
        var scale = Math.Pow(10, Math.Floor(Math.Log10(value)));
        var fraction = value / scale;
        return (fraction <= 1 ? 1
            : fraction <= 2 ? 2
            : fraction <= 2.5 ? 2.5
            : fraction <= 4 ? 4
            : fraction <= 5 ? 5 : 10) * scale;
    }

    private static string CategoryLabel(MetricSnapshot snapshot, double position)
    {
        var index = (int)Math.Round(position);
        return index >= 0 && index < snapshot.Categories.Length ? Text(snapshot.Categories[index]) : "";
    }

    private static double SampleInterval(MetricSnapshot snapshot)
    {
        // Gap markers never set bar widths. Slow server sampling retains its actual interval.
        var intervals = snapshot.Samples.Zip(snapshot.Samples.Skip(1), (left, right) =>
                left.Values.Any(value => value is not null) && right.Values.Any(value => value is not null)
                    ? right.X - left.X
                    : 0)
            .Where(value => value > 0).Order().ToArray();
        return intervals.Length == 0 ? 1000 : intervals[intervals.Length / 2];
    }

    private void UpdateEndCaption(double timestamp, bool force = false)
    {
        var showNow = _pause.IsChecked != true &&
                      Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - timestamp) <= 10_000;
        if (!force && showNow == _endCaptionIsNow) return;

        _endCaptionIsNow = showNow;
        _end.Text = showNow ? Strings.Get("ChartNow") :
            DateTimeOffset.FromUnixTimeMilliseconds((long)timestamp).ToLocalTime().ToString("HH:mm:ss", Strings.Culture);
    }

    private static Dictionary<double, Queue<ObservablePoint>> IndexPoints(IEnumerable<ObservablePoint> previous)
    {
        var points = new Dictionary<double, Queue<ObservablePoint>>();
        foreach (var point in previous)
        {
            var key = point.X!.Value;
            if (!points.TryGetValue(key, out var matches))
            {
                matches = new Queue<ObservablePoint>(1);
                points.Add(key, matches);
            }

            matches.Enqueue(point);
        }

        return points;
    }

    private static ObservablePoint[] Values(MetricSample[] samples, int seriesIndex,
        IEnumerable<ObservablePoint>? previous = null)
    {
        // Keep point identities so each refresh animates changes instead of replaying the initial entrance.
        var points = previous is null ? null : IndexPoints(previous);
        return [.. samples.Select(sample =>
        {
            var point = points is not null && points.TryGetValue(sample.X, out var matches) &&
                        matches.TryDequeue(out var existing)
                ? existing
                : new ObservablePoint();
            point.X = sample.X;
            point.Y = sample.Values[seriesIndex];
            return point;
        })];
    }

    private static string Text(TextValue value)
    {
        return LocalizationService.Current.Render(value);
    }

    private static SolidColorPaint Paint(IBrush? brush, float width = 0)
    {
        var color = (brush as ISolidColorBrush)?.Color ?? Colors.Gray;
        return new SolidColorPaint(new SKColor(color.R, color.G, color.B, color.A))
        { StrokeThickness = width, SKTypeface = ChartTypeface.Value };
    }
}
