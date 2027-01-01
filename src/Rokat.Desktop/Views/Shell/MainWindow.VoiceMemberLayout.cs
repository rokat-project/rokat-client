using Avalonia.Controls;
using Avalonia.Layout;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Keeps voice statuses together and preserves readable nicknames when a narrow panel cannot fit both on one line.</summary>
public sealed partial class MainWindow
{
    private void OnVoiceMemberLayoutChanged(object? sender, SizeChangedEventArgs _)
    {
        var row = sender is StackPanel strip ? strip.Parent as Grid : sender as Grid;
        if (row is null || row.Bounds.Width <= 0) return;
        var statuses = row.Children.OfType<StackPanel>().FirstOrDefault();
        var nickname = row.Children.OfType<Button>().FirstOrDefault();
        if (statuses is null || nickname is null) return;

        var nicknameWidth = Math.Max(48, nickname.FontSize * 3.5);
        var compact = statuses.DesiredSize.Width > 0 &&
                      row.Bounds.Width < 24 + row.ColumnSpacing * 2 + nicknameWidth + statuses.DesiredSize.Width;
        var statusRow = compact ? 1 : 0;
        if (Grid.GetRow(statuses) == statusRow) return;

        Grid.SetRow(statuses, statusRow);
        Grid.SetColumn(statuses, compact ? 0 : 2);
        Grid.SetColumnSpan(statuses, compact ? 3 : 1);
        Grid.SetColumnSpan(nickname, compact ? 2 : 1);
        statuses.HorizontalAlignment = HorizontalAlignment.Right;
        row.RowSpacing = compact ? 2 : 0;
    }
}
