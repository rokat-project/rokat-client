using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace Rokat.Desktop.Views.Video;

/// <summary>Keeps source selection and stream settings independently scrollable, with one vertical flow in narrow windows.</summary>
public sealed partial class StreamPublisherView : UserControl
{
    public StreamPublisherView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateColumns();
        ScreenQualityFields.SizeChanged += (_, _) => UpdateFieldPairs();
        ScreenEncodingFields.SizeChanged += (_, _) => UpdateFieldPairs();
        ResolutionChoices.PropertyChanged += (_, change) =>
        {
            if (change.Property == TemplatedControl.FontSizeProperty) UpdateFieldPairs();
        };
    }

    private void UpdateFieldPairs()
    {
        // Base the layout on the panel and the user's type size, never on a source label.
        var scale = Math.Max(1, ResolutionChoices.FontSize / 15d);
        ArrangePair(ScreenQualityFields, FrameRateField, 2, 248 * scale);
        ArrangePair(ScreenEncodingFields, ScreenBitrateField, 1, 280 * scale);
    }

    private static void ArrangePair(Grid grid, Control second, int weight, double breakpoint)
    {
        if (grid.Bounds.Width <= 0) return;
        var stacked = grid.Bounds.Width < breakpoint;
        grid.Classes.Set("stacked", stacked);
        grid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(weight, GridUnitType.Star);
        grid.RowDefinitions[1].Height = stacked ? GridLength.Auto : new GridLength(0);
        Grid.SetColumn(second, stacked ? 0 : 1);
        Grid.SetRow(second, stacked ? 1 : 0);
    }

    private void UpdateColumns()
    {
        var narrow = Bounds.Width < 840;
        PublisherBodyScroll.VerticalScrollBarVisibility =
            narrow ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
        PublisherDetails.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        PublisherColumns.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 360);
        PublisherColumns.RowDefinitions[0].Height = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        PublisherColumns.RowDefinitions[1].Height = narrow ? GridLength.Auto : new GridLength(0);
        PublisherColumns.RowSpacing = narrow ? 16 : 0;
        PublisherSources.MaxHeight = narrow ? Math.Clamp(Bounds.Height * .55, 220, 360) : double.PositiveInfinity;
        Grid.SetColumnSpan(PublisherSources, narrow ? 2 : 1);
        Grid.SetColumn(PublisherDetails, narrow ? 0 : 1);
        Grid.SetColumnSpan(PublisherDetails, narrow ? 2 : 1);
        Grid.SetRow(PublisherDetails, narrow ? 1 : 0);
        Grid.SetColumnSpan(PublisherErrors, narrow ? 2 : 1);
        Grid.SetRow(StartPublishButton, narrow ? 1 : 0);
        Grid.SetColumn(StartPublishButton, narrow ? 0 : 1);
        Grid.SetColumnSpan(StartPublishButton, narrow ? 2 : 1);
        StartPublishButton.MinWidth = narrow ? 0 : 240;
        StartPublishButton.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }
}
