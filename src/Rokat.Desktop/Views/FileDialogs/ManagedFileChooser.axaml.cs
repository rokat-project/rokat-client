// Window host and activation adapted from Avalonia.Dialogs/ManagedStorageProvider and ManagedFileChooser.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Shows a single owned chooser. Native system dialogs are never entered.</summary>
internal static class ManagedFileDialog
{
    internal static async Task<string[]> ShowAsync(Window owner, PickerOptions options,
        CancellationToken cancellationToken = default, string? initialDirectory = null) =>
        (await ShowCoreAsync(owner, options, cancellationToken, initialDirectory)).Paths;

    internal static async Task<(string Path, bool OverwriteConfirmed)?> ShowSaveAsync(Window owner,
        FilePickerSaveOptions options, CancellationToken cancellationToken = default)
    {
        var result = await ShowCoreAsync(owner, options, cancellationToken);
        return result.Paths is [var path] ? (path, result.OverwriteConfirmed) : null;
    }

    private static async Task<(string[] Paths, bool OverwriteConfirmed)> ShowCoreAsync(Window owner,
        PickerOptions options, CancellationToken cancellationToken, string? initialDirectory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!owner.IsVisible || owner.OwnedWindows.OfType<ManagedFileChooser>().Any()) return ([], false);
        var focus = owner.FocusManager.GetFocusedElement() as Control;
        using var model = new ManagedFileChooserViewModel(options, initialDirectory);
        var window = new ManagedFileChooser(model);
        try
        {
            var result = window.ShowDialog<string[]?>(owner);
            await using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible) window.Close();
            }));
            return (await result ?? [], model.OverwriteConfirmed);
        }
        finally
        {
            if (owner.IsVisible && focus is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }
                && TopLevel.GetTopLevel(focus) == owner) focus.Focus();
        }
    }
}

/// <summary>Routes keyboard, list and card actions to the same chooser and overwrite check.</summary>
internal sealed partial class ManagedFileChooser : Window
{
    private ManagedFileChooserViewModel Model => (ManagedFileChooserViewModel)DataContext!;

    public ManagedFileChooser() => InitializeComponent();

    internal ManagedFileChooser(ManagedFileChooserViewModel model) : this()
    {
        DataContext = model;
        model.CompleteRequested += paths => Close(paths);
        Overwrite.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (Overwrite.IsVisible) KeepFile.Focus();
            else
            {
                NameBox.Focus();
                NameBox.SelectAll();
            }
        };
        model.ItemsReset += RestoreSelection;
        model.FileLocated += item =>
        {
            PART_Files.SelectedItem = item;
            PART_Files.ScrollIntoView(item);
            if (Address.IsFocused) FocusSelectedRow();
        };
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        NameBox.GotFocus += (_, _) =>
        {
            if (PART_Files.SelectedItem is ManagedFileChooserItemViewModel { IsDirectory: true })
                PART_Files.SelectedIndex = -1;
        };
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            if (model.SavingFile)
            {
                NameBox.Focus();
                NameBox.SelectAll();
            }
            else SearchBox.Focus();

            // Let the dialog lay out and process input before asking the filesystem for anything.
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible) model.Start();
            }, DispatcherPriority.Background);
        };
    }

    private void RestoreSelection()
    {
        if (Model.SelectedItems.Count == 0) return;
        if (Model.SelectedItems.Count == 1)
        {
            PART_Files.SelectedItem = Model.SelectedItems[0];
            return;
        }
        var selected = Model.SelectedItems.ToHashSet(ReferenceEqualityComparer.Instance);
        SelectMatching(selected.Contains);
    }

    private void SelectMatching(Func<ManagedFileChooserItemViewModel, bool> matches)
    {
        using (PART_Files.Selection.BatchUpdate())
        {
            PART_Files.Selection.Clear();
            for (var index = 0; index < Model.Items.Count; index++)
            {
                if (!matches(Model.Items[index])) continue;
                var start = index;
                while (index + 1 < Model.Items.Count && matches(Model.Items[index + 1])) index++;
                PART_Files.Selection.SelectRange(start, index);
            }
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not ManagedFileChooserViewModel { ResettingItems: false } model) return;
        var items = PART_Files.Selection.SelectedItems.OfType<ManagedFileChooserItemViewModel>().ToArray();
        if (!model.SelectingFolder && items.Any(i => !i.IsDirectory) && items.Any(i => i.IsDirectory))
        {
            items = items.Where(i => !i.IsDirectory).ToArray();
            // As in Avalonia's chooser, wait for the pending selection transaction to finish.
            Dispatcher.UIThread.Post(RemoveSelectedFolders);
        }
        model.Select(items, e.AddedItems.Count > 0 ? e.AddedItems[^1] as ManagedFileChooserItemViewModel : null);
    }

    private void RemoveSelectedFolders()
    {
        if (!IsVisible || !Model.SelectedItems.Any(i => !i.IsDirectory)) return;
        var selection = PART_Files.Selection;
        using (selection.BatchUpdate())
        {
            foreach (var index in selection.SelectedIndexes.ToArray())
                if (Model.Items[index].IsDirectory) selection.Deselect(index);
        }
    }

    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not StyledElement { DataContext: ManagedFileChooserItemViewModel item }) return;
        Model.Activate(item);
        e.Handled = true;
    }

    private void OnFilesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (PART_Files.SelectedItem is ManagedFileChooserItemViewModel item && Model.SelectedItems.Count == 1)
            Model.Activate(item);
        else Model.Ok();
        e.Handled = true;
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (FileTypes.IsDropDownOpen) return;
        if (e.Key == Key.A && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta &&
            Model.ShowSelectionSummary && !Model.FilterPending &&
            (PART_Files.IsKeyboardFocusWithin || ReferenceEquals(e.Source, PART_Files) ||
             SearchBox.IsFocused && !Model.HasSearch))
        {
            SelectMatching(static item => !item.IsDirectory);
            if (SearchBox.IsFocused && PART_Files.SelectedIndex >= 0) PART_Files.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (Overwrite.IsVisible) Model.ConfirmOverwrite(false);
            else if (Model.AddressEdited) Model.AddressText = Model.Location;
            else if (Model.HasSearch) Model.Search = string.Empty;
            else Close();
            e.Handled = true;
        }
        else if (!Overwrite.IsVisible && e.Key == Key.F && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnAddressFocus(object? sender, RoutedEventArgs e) => Address.SelectAll();

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Model.ApplyAddress(false);
        e.Handled = true;
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter) || e.KeyModifiers != KeyModifiers.None ||
            Model.Items.Count == 0 || Model.FilterPending) return;
        e.Handled = true;
        if (e.Key == Key.Enter && Model.HasSearch && !Model.Loading && Model.Items.Count == 1)
        {
            Model.Activate(Model.Items[0]);
            return;
        }
        PART_Files.SelectedIndex = 0;
        PART_Files.ScrollIntoView(0);
        FocusSelectedRow();
    }

    private void FocusSelectedRow()
    {
        PART_Files.UpdateLayout();
        (PART_Files.ContainerFromIndex(PART_Files.SelectedIndex) ?? PART_Files).Focus(NavigationMethod.Directional);
    }

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Model.Ok();
        e.Handled = true;
    }

    private void OnShortcut(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ManagedFileChooserItemViewModel item }) Model.Navigate(item.Path);
    }

    private void OnSort(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string column } && Enum.TryParse<FileDialogSort>(column, out var sort))
            Model.Sort(sort);
    }

    private void OnShowCards(object? sender, RoutedEventArgs e) => ChangeView(true);
    private void OnShowList(object? sender, RoutedEventArgs e) => ChangeView(false);

    private void ChangeView(bool cards)
    {
        Model.IsCardsView = cards;
        if (PART_Files.SelectedItem is { } item) PART_Files.ScrollIntoView(item);
    }

    private void OnGoUp(object? sender, RoutedEventArgs e) => Model.GoUp();

    private void OnClearSearch(object? sender, RoutedEventArgs e)
    {
        Model.Search = string.Empty;
        SearchBox.Focus();
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Model.Ok();
    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
    private void OnReplace(object? sender, RoutedEventArgs e) => Model.ConfirmOverwrite(true);
    private void OnKeep(object? sender, RoutedEventArgs e) => Model.ConfirmOverwrite(false);
}
