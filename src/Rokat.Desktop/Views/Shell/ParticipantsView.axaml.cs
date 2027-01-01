using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Shows the participant list with a scroll bar on pointer or keyboard focus.</summary>
public sealed partial class ParticipantsView : UserControl
{
    public ParticipantsView()
    {
        InitializeComponent();
        MemberScrollViewer.ScrollChanged += (_, _) => UpdateScrollBar();
        MemberPanel.PointerEntered += (_, _) => UpdateScrollBar();
        MemberPanel.PointerExited += (_, _) => UpdateScrollBar();
        MemberPanel.GotFocus += (_, _) => UpdateScrollBar();
        MemberPanel.LostFocus += (_, _) => Dispatcher.UIThread.Post(UpdateScrollBar);
        MemberScrollBar.PropertyChanged += (_, args) =>
        {
            if (args.Property == RangeBase.ValueProperty &&
                Math.Abs(MemberScrollViewer.Offset.Y - MemberScrollBar.Value) > 0.01)
                MemberScrollViewer.Offset = new Vector(MemberScrollViewer.Offset.X, MemberScrollBar.Value);
        };
    }

    private void UpdateScrollBar()
    {
        MemberScrollBar.Maximum = Math.Max(0, MemberScrollViewer.Extent.Height - MemberScrollViewer.Viewport.Height);
        MemberScrollBar.ViewportSize = MemberScrollViewer.Viewport.Height;
        MemberScrollBar.Value = MemberScrollViewer.Offset.Y;
        MemberScrollBar.IsVisible = (MemberPanel.IsPointerOver || MemberPanel.IsKeyboardFocusWithin) &&
                                    MemberScrollBar.Maximum > 0;
    }
}
