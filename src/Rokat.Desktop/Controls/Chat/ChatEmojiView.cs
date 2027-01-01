using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Controls.Profile;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Displays Unicode or a server-local animated emoji with a named fallback after deletion.</summary>
public sealed class ChatEmojiView : UserControl
{
    public static readonly StyledProperty<string?> EmojiProperty =
        AvaloniaProperty.Register<ChatEmojiView, string?>(nameof(Emoji));

    public static readonly StyledProperty<ViewModels.Chat.ServerEmojiCatalogViewModel?> CatalogProperty =
        AvaloniaProperty.Register<ChatEmojiView, ViewModels.Chat.ServerEmojiCatalogViewModel?>(nameof(Catalog));

    public static readonly StyledProperty<double> ImageSizeProperty =
        AvaloniaProperty.Register<ChatEmojiView, double>(nameof(ImageSize), 24);

    private readonly ProfileMediaView _media = new()
    { HoverOnly = true, ServerEmoji = true, Width = 24, Height = 24, Stretch = Stretch.Uniform };

    private readonly TextBlock _fallback = new()
    {
        FontFamily = App.EmojiFontFamily,
        MaxWidth = 160,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
    };

    private CancellationTokenSource? _load;
    private long _generation;
    private bool _scheduled;
    private bool _attached;
    private readonly List<Visual> _visibilityAncestors = [];

    public ChatEmojiView()
    {
        Bind(FontSizeProperty, this.GetResourceObservable("RokatReactionEmojiFontSize"));
        Content = new Grid { Children = { _media, _fallback } };
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            if (Catalog is { } catalog) catalog.Items.CollectionChanged += OnCatalogChanged;
            foreach (var ancestor in this.GetSelfAndVisualAncestors())
            {
                _visibilityAncestors.Add(ancestor);
                ancestor.PropertyChanged += OnVisibilityChanged;
            }

            ScheduleRefresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            if (Catalog is { } catalog) catalog.Items.CollectionChanged -= OnCatalogChanged;
            foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnVisibilityChanged;
            _visibilityAncestors.Clear();
            _generation++;
            ClearMedia();
            ToolTip.SetTip(this, null);
        };
    }

    public string? Emoji
    {
        get => GetValue(EmojiProperty);
        set => SetValue(EmojiProperty, value);
    }

    public ViewModels.Chat.ServerEmojiCatalogViewModel? Catalog
    {
        get => GetValue(CatalogProperty);
        set => SetValue(CatalogProperty, value);
    }

    public double ImageSize
    {
        get => GetValue(ImageSizeProperty);
        set => SetValue(ImageSizeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ImageSizeProperty) _media.Width = _media.Height = ImageSize;
        if (change.Property == CatalogProperty)
        {
            if (change.OldValue is ViewModels.Chat.ServerEmojiCatalogViewModel old) old.Items.CollectionChanged -= OnCatalogChanged;
            if (_attached && Catalog is { } current) current.Items.CollectionChanged += OnCatalogChanged;
        }

        if (change.Property == CatalogProperty || change.Property == EmojiProperty) ScheduleRefresh();
    }

    private void OnCatalogChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty) ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        if (_scheduled) return;
        _scheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scheduled = false;
            _ = RefreshAsync();
        });
    }

    private void ClearMedia()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _media.Content = null;
    }

    private async Task RefreshAsync()
    {
        var generation = ++_generation;
        ClearMedia();
        _media.IsLoading = false;
        _fallback.IsVisible = true;
        if (Emoji is not { } key || !RokatEmojiText.IsServerEmoji(key.AsSpan()))
        {
            _fallback.Text = Emoji;
            _fallback.FontFamily = App.EmojiFontFamily;
            ToolTip.SetTip(this, Emoji is { } symbol ? RokatEmojiText.CreateTooltip(this, EmojiShortcodes.GetName(symbol)) : null);
            return;
        }

        _fallback.FontFamily = FontFamily;
        _fallback.Text = null;
        ToolTip.SetTip(this, null);
        if (!_attached || !IsEffectivelyVisible) return;
        var catalog = Catalog;
        catalog?.RequestForDisplay();
        var emoji = catalog?.FindByKey(key);
        var name = emoji?.Name ?? "emoji";
        _fallback.Text = $":{name}:";
        ToolTip.SetTip(this, RokatEmojiText.CreateTooltip(this, name));
        if (emoji is null || emoji.DeletedAt is not null || catalog is null) return;
        _load = new CancellationTokenSource();
        var token = _load.Token;
        _media.IsLoading = true;
        _fallback.IsVisible = false;
        try
        {
            var content = await catalog.ReadAsync(emoji, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            _media.Content = content;
            _fallback.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            /* Keep the named fallback when image content cannot be read. */
        }
        finally
        {
            if (generation == _generation)
            {
                _media.IsLoading = false;
                _fallback.IsVisible = _media.Content is null;
            }
        }
    }
}
