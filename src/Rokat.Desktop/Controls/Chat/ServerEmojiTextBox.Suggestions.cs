using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Combines local Unicode names and channel emoji without moving keyboard focus out of the editor.</summary>
public sealed partial class ServerEmojiTextBox
{
    private Popup? _emojiPopup;
    private ListBox? _emojiSuggestions;
    private ServerEmojiCatalogViewModel? _suggestionCatalog;
    private string? _suggestionText;
    private int _suggestionStart;
    private int _suggestionEnd;
    private string? _dismissedEmojiText;
    private int _dismissedEmojiCaret;
    private bool _suggestionRefreshQueued;
    private bool _suggestionsAttached;

    internal Popup? EmojiSuggestionPopup => _emojiPopup;
    internal ListBox? EmojiSuggestions => _emojiSuggestions;

    private void InitializeEmojiSuggestions()
    {
        AttachedToVisualTree += (_, _) =>
        {
            _suggestionsAttached = true;
            UpdateSuggestionCatalog();
            QueueEmojiSuggestions();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _suggestionsAttached = false;
            SetSuggestionCatalog(null);
            CloseEmojiSuggestions();
            if (_emojiPopup is { } popup)
            {
                ((ISetLogicalParent)popup).SetParent(null);
                _emojiPopup = null;
                _emojiSuggestions = null;
            }
        };
        GotFocus += (_, _) =>
        {
            _dismissedEmojiText = null;
            QueueEmojiSuggestions();
        };
        LostFocus += (_, _) => CloseEmojiSuggestions();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == CatalogProperty)
            {
                CancelPendingInput();
                UpdateSuggestionCatalog();
                QueueEmojiSuggestions();
            }
            else if (args.Property == TextProperty || args.Property == CaretIndexProperty ||
                     args.Property == SelectionStartProperty || args.Property == SelectionEndProperty)
                QueueEmojiSuggestions();
        };
    }

    private void UpdateSuggestionCatalog() => SetSuggestionCatalog(_suggestionsAttached ? Catalog : null);

    private void SetSuggestionCatalog(ServerEmojiCatalogViewModel? catalog)
    {
        if (ReferenceEquals(_suggestionCatalog, catalog)) return;
        if (_suggestionCatalog is { } old)
        {
            old.Items.CollectionChanged -= OnSuggestionCatalogChanged;
            old.PropertyChanged -= OnSuggestionCatalogStateChanged;
        }
        _suggestionCatalog = catalog;
        if (_emojiSuggestions?.ItemsSource is AvaloniaList<EmojiChoice> choices) choices.Clear();
        if (catalog is not null)
        {
            catalog.Items.CollectionChanged += OnSuggestionCatalogChanged;
            catalog.PropertyChanged += OnSuggestionCatalogStateChanged;
        }
        CloseEmojiSuggestions();
    }

    private void OnSuggestionCatalogStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ServerEmojiCatalogViewModel.IsRefreshing)) QueueEmojiSuggestions();
    }

    private void OnSuggestionCatalogChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        QueueEmojiSuggestions();

    private void QueueEmojiSuggestions()
    {
        if (_suggestionRefreshQueued || !_suggestionsAttached || !IsFocused) return;
        if (_emojiPopup?.IsOpen != true && _dismissedEmojiText is null && Text?.Contains(':') != true) return;
        _suggestionRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _suggestionRefreshQueued = false;
            RefreshEmojiSuggestions();
        });
    }

    private void EnsureEmojiPopup()
    {
        if (_emojiPopup is not null) return;
        var list = new ListBox
        {
            ItemsSource = new AvaloniaList<EmojiChoice>(),
            MaxHeight = 216,
            Focusable = false,
            Background = null,
            BorderThickness = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<EmojiChoice>((emoji, _) =>
            {
                if (emoji is null) return null;
                Control icon = emoji.ServerEmoji is null
                    ? new TextBlock
                    {
                        Text = emoji.Symbol,
                        FontFamily = App.EmojiFontFamily,
                        FontSize = 20,
                        TextAlignment = Avalonia.Media.TextAlignment.Center
                    }
                    : new ChatEmojiView { Emoji = emoji.Symbol, Catalog = _suggestionCatalog, ImageSize = 24 };
                icon.Width = 24;
                icon.VerticalAlignment = VerticalAlignment.Center;
                var label = new TextBlock
                {
                    Text = $":{emoji.Name}:",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(label, 1);
                return new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    ColumnSpacing = 8,
                    Children = { icon, label }
                };
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.AddHandler(PointerPressedEvent, OnEmojiSuggestionPointerPressed, RoutingStrategies.Tunnel, true);
        var title = new TextBlock { Text = Strings.Get("UiEmoji"), FontWeight = Avalonia.Media.FontWeight.SemiBold };
        title.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("RokatMutedBrush"));
        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            Child = new StackPanel { Spacing = 4, Children = { title, list } }
        };
        frame.Bind(Border.BackgroundProperty, this.GetResourceObservable("RokatPopupBrush"));
        frame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("RokatBorderBrush"));
        frame.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ControlCornerRadius"));
        _emojiSuggestions = list;
        _emojiPopup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.TopEdgeAlignedLeft,
            VerticalOffset = -6,
            IsLightDismissEnabled = false,
            Child = frame
        };
        ((ISetLogicalParent)_emojiPopup).SetParent(this);
    }

    private void RefreshEmojiSuggestions()
    {
        var text = Text ?? string.Empty;
        var caret = Math.Clamp(CaretIndex, 0, text.Length);
        if (text != _dismissedEmojiText || caret != _dismissedEmojiCaret) _dismissedEmojiText = null;
        if (!_suggestionsAttached || !IsFocused || IsReadOnly || !IsEffectivelyEnabled ||
            SelectionStart != SelectionEnd ||
            (text == _dismissedEmojiText && caret == _dismissedEmojiCaret) ||
            !ServerEmojiText.TryGetQuery(text, caret, out var start, out var query))
        {
            CloseEmojiSuggestions();
            return;
        }

        _suggestionCatalog?.RequestForInput();
        if (_suggestionCatalog is { IsRefreshing: true })
        {
            CloseEmojiSuggestions();
            return;
        }
        var items = FindSuggestions(query);
        if (items.Length == 0)
        {
            CloseEmojiSuggestions();
            return;
        }

        EnsureEmojiPopup();
        var popup = _emojiPopup!;
        var list = _emojiSuggestions!;
        var selected = popup.IsOpen && _suggestionStart == start && text == _suggestionText
            ? (list.SelectedItem as EmojiChoice)?.Symbol : null;
        // Keep the leading rows and their loaded images when the user narrows a prefix.
        var rows = (AvaloniaList<EmojiChoice>)list.ItemsSource!;
        var keep = 0;
        while (keep < rows.Count && keep < items.Length && rows[keep] == items[keep]) keep++;
        if (keep < rows.Count) rows.RemoveRange(keep, rows.Count - keep);
        if (keep < items.Length) rows.AddRange(new ArraySegment<EmojiChoice>(items, keep, items.Length - keep));
        list.SelectedIndex = selected is not null ? Array.FindIndex(items, item => item.Symbol == selected) : 0;
        if (list.SelectedIndex < 0) list.SelectedIndex = 0;
        _suggestionText = text;
        _suggestionStart = start;
        _suggestionEnd = caret;
        popup.Width = Math.Max(180, Math.Min(360, Bounds.Width));
        popup.IsOpen = true;
        if (list.SelectedItem is { } current) list.ScrollIntoView(current);
    }

    private EmojiChoice[] FindSuggestions(string query)
    {
        var choices = new List<EmojiChoice>();
        HashSet<string>? reserved = null;
        if (_suggestionCatalog is { } catalog)
        {
            foreach (var item in catalog.Items)
            {
                if (item.DeletedAt is not null || !item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) continue;
                reserved ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (reserved.Add(item.Name)) choices.Add(new EmojiChoice(item.ReactionKey, item.Name, item));
            }
            choices.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        }
        // Both lists are already ordered. An exact Unicode match precedes server prefix matches.
        foreach (var (name, symbol) in EmojiShortcodes.Find(query, reserved))
        {
            var choice = new EmojiChoice(symbol, name);
            if (name.Length == query.Length) choices.Insert(0, choice);
            else choices.Add(choice);
        }
        return choices.ToArray();
    }

    internal bool HandleEmojiSuggestionKey(KeyEventArgs args)
    {
        if (_suggestionRefreshQueued && args.Key is Key.Up or Key.Down or Key.Enter or Key.Tab or Key.Escape)
            RefreshEmojiSuggestions();
        if (_emojiPopup is not { IsOpen: true } || _emojiSuggestions is not { } list) return false;
        if (args.Key == Key.Escape)
        {
            DismissEmojiSuggestions();
            args.Handled = true;
            return true;
        }

        if (args.KeyModifiers != KeyModifiers.None || list.ItemCount == 0) return false;
        switch (args.Key)
        {
            case Key.Up or Key.Down:
                var direction = args.Key == Key.Up ? -1 : 1;
                list.SelectedIndex = (list.SelectedIndex + direction + list.ItemCount) % list.ItemCount;
                if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
                break;
            case Key.Enter or Key.Tab:
                // A full draft must not be sent when completion would exceed the wire length limit.
                InsertEmojiSuggestion();
                break;
            default:
                return false;
        }

        args.Handled = true;
        return true;
    }

    private void OnEmojiSuggestionPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(null).Properties.IsLeftButtonPressed ||
            args.Source is not Control { DataContext: EmojiChoice emoji } || _emojiSuggestions is not { } list) return;
        list.SelectedItem = emoji;
        if (InsertEmojiSuggestion()) args.Handled = true;
    }

    private bool InsertEmojiSuggestion()
    {
        if (_emojiPopup is not { IsOpen: true } || _emojiSuggestions?.SelectedItem is not EmojiChoice emoji ||
            _suggestionCatalog is { IsRefreshing: true } ||
            _suggestionCatalog?.FindActiveByName(emoji.Name)?.Id != emoji.ServerEmoji?.Id ||
            Text != _suggestionText || CaretIndex != _suggestionEnd || SelectionStart != SelectionEnd)
        {
            CloseEmojiSuggestions();
            return false;
        }

        var inserted = ReplaceRange(_suggestionStart, _suggestionEnd, emoji.Symbol);
        CloseEmojiSuggestions();
        if (inserted) Focus();
        return inserted;
    }

    private void DismissEmojiSuggestions()
    {
        _dismissedEmojiText = Text;
        _dismissedEmojiCaret = CaretIndex;
        CloseEmojiSuggestions();
    }

    private void CloseEmojiSuggestions()
    {
        _suggestionText = null;
        if (_emojiPopup is { } popup) popup.IsOpen = false;
    }
}
