using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Rokat.Desktop.Views.Overlay;

/// <summary>Renders voice rows in a transparent window whose native adapter owns positioning and input pass-through.</summary>
public sealed partial class GameOverlayWindow : Window
{
    public const double ParticipantRowHeight = 40;
    public const double OverflowRowHeight = 28;
    private const int MaximumParticipantRows = 6;
    private const double ViewportHeightFraction = .4;
    // Row padding, avatar, gap, room for an ellipsis, and four status icons with their margins.
    internal const double MinimumLayoutWidth = 148;
    internal const double MinimumPreferredWidth = 204;
    internal const double MaximumPreferredWidth = 288;

    private readonly StackPanel _participantRows;
    private readonly Grid _participantLayout;

    public GameOverlayWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _participantRows = this.FindControl<StackPanel>("ParticipantRows")!;
        _participantLayout = this.FindControl<Grid>("ParticipantLayout")!;
        SetPanelVisible(false);
    }

    internal GameOverlayWindow(ViewModels.Overlay.GameOverlayViewModel model, double initialLayoutHeight) : this()
    {
        DataContext = model;
        _participantLayout.Height = initialLayoutHeight;
    }

    internal static int CalculateVisibleCapacity(double availableHeight, int participantCount)
    {
        if (participantCount == 0 || availableHeight < ParticipantRowHeight) return 0;
        var minimumHeight = ParticipantRowHeight + (participantCount > 1 ? OverflowRowHeight : 0);
        var heightLimit = Math.Min(availableHeight, Math.Max(minimumHeight, availableHeight * ViewportHeightFraction));
        if (participantCount <= MaximumParticipantRows && participantCount * ParticipantRowHeight <= heightLimit)
            return participantCount;

        return Math.Clamp((int)Math.Floor((heightLimit - OverflowRowHeight) / ParticipantRowHeight),
            0, MaximumParticipantRows);
    }

    internal double FitContent(double maximumWidth, double height)
    {
        _participantLayout.Height = height;
        maximumWidth = Math.Min(maximumWidth, MaximumPreferredWidth);
        _participantRows.Measure(new Size(maximumWidth, height));
        var width = Math.Clamp(Math.Ceiling(_participantRows.DesiredSize.Width),
            Math.Min(MinimumPreferredWidth, maximumWidth), maximumWidth);
        _participantLayout.Width = width;
        return width;
    }

    internal void SetPanelVisible(bool visible)
    {
        if (Content is Control panel) panel.Opacity = visible ? 1 : 0;
    }
}
