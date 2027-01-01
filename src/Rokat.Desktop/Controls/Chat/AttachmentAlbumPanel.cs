using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Arranges message attachments in at most two responsive columns while preserving each preview's proportions.</summary>
public sealed class AttachmentAlbumPanel : Panel
{
    private const double Gap = 8;

    public AttachmentAlbumPanel()
    {
        MaxWidth = 640;
        HorizontalAlignment = HorizontalAlignment.Left;
    }

    private bool IsTrackList => Children.Count > 0 && Children.All(child =>
        child.DataContext is FileAttachmentDto file && FileContentKinds.IsAudio(file.FileName, file.ContentType));

    private int Columns(double width)
    {
        return Children.Count > 1 && width >= 400 && !IsTrackList ? 2 : 1;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = Math.Min(IsTrackList ? Files.FileVideoPlayerView.CompactAudioWidth : 640, availableSize.Width);
        var columns = Columns(width);
        var cell = (width - Gap * (columns - 1)) / columns;
        double height = 0, rowHeight = 0, desiredWidth = 0;
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            child.Measure(new Size(cell, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            if (index % columns != columns - 1 && index != Children.Count - 1) continue;
            height += rowHeight + (index == Children.Count - 1 ? 0 : Gap);
            rowHeight = 0;
        }

        return new Size(columns > 1 ? width : desiredWidth, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var cell = Math.Max(0, (finalSize.Width - Gap * (columns - 1)) / columns);
        double y = 0, rowHeight = 0;
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            var height = child.DesiredSize.Height;
            child.Arrange(new Rect(index % columns * (cell + Gap), y, cell, height));
            rowHeight = Math.Max(rowHeight, height);
            if (index % columns != columns - 1) continue;
            y += rowHeight + Gap;
            rowHeight = 0;
        }

        return finalSize;
    }
}
