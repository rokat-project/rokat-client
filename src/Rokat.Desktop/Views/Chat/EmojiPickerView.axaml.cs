using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Arranges both virtualized emoji grids and limits the server section to half the results area.</summary>
public partial class EmojiPickerView : UserControl
{
    private const int CellSize = 40;
    private EmojiPickerViewModel? _viewModel;
    private int _gridColumns = 9;

    public EmojiPickerView()
    {
        InitializeComponent();
        EmojiResults.SizeChanged += (_, _) => UpdateLayoutBounds();
        ServerHeading.SizeChanged += (_, _) => LimitServerHeight();
    }

    internal static Flyout CreateFlyout(EmojiPickerViewModel picker, TopLevel? host)
    {
        var view = new EmojiPickerView { DataContext = picker };
        if (host is not null)
        {
            view.MaxWidth = Math.Max(180, host.ClientSize.Width - 40);
            view.MaxHeight = Math.Max(160, host.ClientSize.Height - 64);
        }

        var flyout = new Flyout { Content = view };
        flyout.FlyoutPresenterClasses.Add("emojiPicker");
        return flyout;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveModel();
        Dispatcher.UIThread.Post(() => EmojiSearch.Focus());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) ObserveModel();
    }

    private void ObserveModel()
    {
        var model = DataContext as EmojiPickerViewModel;
        if (!ReferenceEquals(_viewModel, model))
        {
            if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = model;
            if (model is not null) model.PropertyChanged += OnViewModelPropertyChanged;
        }

        SetRows(EmojiGrid, model?.Items);
        SetRows(ServerEmojiGrid, model?.ServerItems);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EmojiPickerViewModel.Items)) SetRows(EmojiGrid, _viewModel?.Items);
        if (args.PropertyName == nameof(EmojiPickerViewModel.ServerItems)) SetRows(ServerEmojiGrid, _viewModel?.ServerItems);
    }

    private void UpdateLayoutBounds()
    {
        LimitServerHeight();
        // Reserve the same scrollbar gutter in both grids so their columns line up.
        var columns = Math.Max(1, (int)((EmojiResults.Bounds.Width - 12) / CellSize));
        if (_gridColumns == columns) return;
        _gridColumns = columns;
        SetRows(EmojiGrid, _viewModel?.Items);
        SetRows(ServerEmojiGrid, _viewModel?.ServerItems);
    }

    private void LimitServerHeight()
    {
        var available = Math.Max(0, EmojiResults.Bounds.Height / 2 - ServerSection.Margin.Bottom);
        var heading = ServerHeading.Bounds.Height + ServerSection.RowSpacing;
        var rows = Math.Max(1, Math.Floor((available - heading) / CellSize));
        ServerSection.MaxHeight = Math.Min(available, heading + rows * CellSize);
    }

    private void SetRows(ListBox grid, IReadOnlyList<EmojiChoice>? items)
    {
        grid.ItemsSource = items?.Chunk(_gridColumns).Select(row => new EmojiRow(row)).ToArray();
    }

    private void EmojiKeyDown(object? sender, KeyEventArgs args)
    {
        if (sender is not Button { DataContext: EmojiChoice current } || _viewModel is not { } model ||
            args.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        var server = current.ServerEmoji is not null;
        var items = server ? model.ServerItems : model.Items;
        var grid = server ? ServerEmojiGrid : EmojiGrid;
        var index = FindEmojiIndex(items, current.Symbol);
        if (index < 0) return;
        var delta = args.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -_gridColumns, _ => _gridColumns };
        var targetIndex = Math.Clamp(index + delta, 0, items.Count - 1);
        args.Handled = true;
        if (targetIndex == index) return;
        var target = items[targetIndex];
        grid.ScrollIntoView(targetIndex / _gridColumns);
        Dispatcher.UIThread.Post(() => grid.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.DataContext is EmojiChoice choice && choice.Symbol == target.Symbol)
            ?.Focus());
    }

    private static int FindEmojiIndex(IReadOnlyList<EmojiChoice> items, string symbol)
    {
        for (var index = 0; index < items.Count; index++)
            if (items[index].Symbol == symbol) return index;

        return -1;
    }
}
