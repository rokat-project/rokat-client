using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Filters standard and server emoji into separate grids with a shared search and category selection.</summary>
public sealed partial class EmojiPickerViewModel : ObservableObject, IDisposable
{
    private readonly EmojiRecentStore _recent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchText))]
    private partial string SearchTextValue { get; set; } = string.Empty;

    private bool _disposed;
    private bool _refreshingCategories;

    public EmojiPickerViewModel() : this(EmojiPickerPreferences.ForCurrentProfile())
    {
    }

    internal EmojiPickerViewModel(EmojiRecentStore recent)
    {
        _recent = recent;
        Reset();
    }

    public event Action<string>? EmojiSelected;

    internal static EmojiPickerViewModel CreateForServer(ServerEmojiCatalogViewModel catalog)
    {
        var picker = new EmojiPickerViewModel();
        picker.ConfigureServerEmojis(catalog);
        _ = catalog.RefreshAsync();
        return picker;
    }

    [ObservableProperty]
    public partial ServerEmojiCatalogViewModel? ServerCatalog { get; private set; }

    public void ConfigureServerEmojis(ServerEmojiCatalogViewModel catalog)
    {
        if (ServerCatalog is { } previous)
        {
            previous.Items.CollectionChanged -= OnServerEmojisChanged;
            previous.PropertyChanged -= OnCatalogStateChanged;
        }
        ServerCatalog = catalog;
        catalog.Items.CollectionChanged += OnServerEmojisChanged;
        catalog.PropertyChanged += OnCatalogStateChanged;
        RefreshServerItems();
    }

    private void OnCatalogStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ServerEmojiCatalogViewModel.IsRefreshing) && ServerCatalog?.IsRefreshing == false)
            RefreshServerItems();
        else if (args.PropertyName is nameof(ServerEmojiCatalogViewModel.IsRefreshing) or
            nameof(ServerEmojiCatalogViewModel.CatalogLoadError))
            OnPropertyChanged(nameof(EmptyText));
    }

    private void OnServerEmojisChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        // A full refresh replaces the catalog one item at a time. Rebuild once when it finishes.
        if (ServerCatalog?.IsRefreshing == false) RefreshServerItems();
    }

    [RelayCommand]
    private void SelectEmoji(EmojiChoice? choice)
    {
        if (choice is null || _disposed) return;
        var remembered = choice.ServerEmoji is { } emoji
            ? ServerItems.Contains(choice) && ServerCatalog?.TryRemember(emoji.Id) == true
            : Items.Contains(choice) && _recent.TryRemember(choice.Symbol);
        if (!remembered) return;
        if (SelectedCategory?.Category == EmojiCategory.Recent) RefreshItems();
        EmojiSelected?.Invoke(choice.Symbol);
    }

    [ObservableProperty] public partial IReadOnlyList<EmojiCategoryChoice> Categories { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoItems), nameof(HasStandardItems))]
    public partial IReadOnlyList<EmojiChoice> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoItems), nameof(HasServerItems))]
    public partial IReadOnlyList<EmojiChoice> ServerItems { get; private set; } = [];

    public bool HasStandardItems => Items.Count > 0;
    public bool HasServerItems => ServerItems.Count > 0;
    public bool HasNoItems => !HasStandardItems && !HasServerItems;

    public TextValue EmptyText
    {
        get
        {
            var searching = !string.IsNullOrWhiteSpace(SearchText);
            if ((searching || SelectedCategory?.Category == EmojiCategory.Recent) && ServerCatalog is { } catalog)
            {
                if (catalog.IsRefreshing) return TextValue.Resource("ServerEmojiLoading");
                if (catalog.CatalogLoadError is { } error) return error;
            }
            return TextValue.Resource(searching ? "UiNoEmojiFound" : "EmojiPickerEmptyCategory");
        }
    }

    [AllowNull]
    public string SearchText
    {
        get => SearchTextValue;
        set => SearchTextValue = value ?? string.Empty;
    }

    partial void OnSearchTextValueChanged(string value)
    {
        if (_refreshingCategories) return;
        if (!string.IsNullOrWhiteSpace(value) && SelectedCategory?.Category != EmojiCategory.All)
            SelectedCategory = Categories.FirstOrDefault(category => category.Category == EmojiCategory.All);
        else RefreshItems();
    }

    [ObservableProperty] public partial EmojiCategoryChoice? SelectedCategory { get; set; }

    partial void OnSelectedCategoryChanged(EmojiCategoryChoice? value)
    {
        if (!_refreshingCategories) RefreshItems();
    }

    public void Reset()
    {
        _refreshingCategories = true;
        try
        {
            SearchText = string.Empty;
            Categories = (EmojiCategoryChoice[])[.. EmojiPickerPolicy.GetCategories(_recent.Items)
                .Select(category => new EmojiCategoryChoice(category, TextValue.Resource(category switch
                {
                    EmojiCategory.All => "UiAll",
                    EmojiCategory.Server => "EmojiCategoryOther",
                    _ => "EmojiCategory" + category
                })))];
            SelectedCategory = Categories[0];
        }
        finally
        {
            _refreshingCategories = false;
        }

        RefreshItems();
    }

    private void RefreshItems()
    {
        var category = SelectedCategory?.Category ?? EmojiCategory.All;
        Items = [.. EmojiPickerPolicy.GetItems(category, SearchText, _recent.Items)
            .Select(entry => new EmojiChoice(entry.Symbol, entry.Name))];
        RefreshServerItems();
    }

    private void RefreshServerItems()
    {
        OnPropertyChanged(nameof(EmptyText));
        var category = SelectedCategory?.Category ?? EmojiCategory.All;
        if (ServerCatalog is not { } catalog || category is not (EmojiCategory.All or EmojiCategory.Recent))
        {
            ServerItems = [];
            return;
        }

        var available = category == EmojiCategory.Recent ? catalog.Recent : catalog.Available;
        var query = SearchText.Trim();
        ServerItems = [.. available.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(item => new EmojiChoice(item.ReactionKey, item.Name, item))];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ServerCatalog is { } catalog)
        {
            catalog.Items.CollectionChanged -= OnServerEmojisChanged;
            catalog.PropertyChanged -= OnCatalogStateChanged;
        }
        EmojiSelected = null;
    }
}
