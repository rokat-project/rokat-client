using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Edits the same public card in server setup and in the owner's Network settings.</summary>
public sealed partial class NetworkPublicationEditorViewModel : ObservableObject
{
    private static readonly string[] CategoryIds =
    [
        "gaming", "team-finder", "clans", "esports", "roleplay", "game-servers", "social", "memes",
        "anime", "fandoms", "creators", "music", "creative", "technology", "other"
    ];
    private readonly Action _changed;
    private bool _refreshing;
    private bool _editingLanguageInput;
    private string _languageInput = string.Empty;

    public NetworkPublicationEditorViewModel(Action changed)
    {
        _changed = changed;
        Choices = (NetworkCategoryChoice[])[.. CategoryIds.Select(id => new NetworkCategoryChoice(id, OnChoiceChanged))];
    }

    public IReadOnlyList<NetworkCategoryChoice> Choices { get; }
    public IReadOnlyList<NetworkLanguageChoice> Languages => NetworkLanguageChoice.All;
    public string LanguageInput
    {
        get => _languageInput;
        set
        {
            if (!SetProperty(ref _languageInput, value ?? string.Empty)) return;
            _editingLanguageInput = true;
            try { Language = FindLanguage(value)?.Code ?? value?.Trim().ToLowerInvariant() ?? string.Empty; }
            finally { _editingLanguageInput = false; }
        }
    }
    [ObservableProperty] public partial string Categories { get; set; } = string.Empty;
    [ObservableProperty] public partial string Tags { get; set; } = string.Empty;
    [ObservableProperty] public partial string Language { get; set; } = string.Empty;
    [ObservableProperty] public partial string Description { get; set; } = string.Empty;

    public bool FitsDraft => Categories.Length <= 256 && Tags.Length <= 512 &&
                             Language.Length <= 32 && Description.Length <= 1024;
    public string? CategoriesError
    {
        get
        {
            var categories = Split(Categories);
            return categories.Length is < 1 or > 3 || categories.Distinct(StringComparer.Ordinal).Count() != categories.Length ||
                !categories.All(CategoryIds.Contains) ? Strings.Get("NetworkAdminCardCategoriesRequired") : null;
        }
    }
    public string? TagsError
    {
        get
        {
            var tags = Split(Tags).Select(tag => tag.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            return tags.Length > 5 || tags.Any(tag => tag.Length is < 2 or > 24 ||
                tag.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
                ? Strings.Get("NetworkAdminCardTagsInvalid") : null;
        }
    }
    public string? LanguageError
    {
        get
        {
            var language = Language.Trim();
            return language.Length is < 2 or > 3 || language.Any(character => !char.IsAsciiLetter(character))
                ? Strings.Get("NetworkAdminCardLanguageInvalid") : null;
        }
    }
    public string? DescriptionError
    {
        get
        {
            var description = Description.Trim();
            return description.EnumerateRunes().Count() is < 1 or > 200 || description.Any(char.IsControl)
                ? Strings.Get("NetworkAdminCardDescriptionInvalid") : null;
        }
    }
    public string? IncompleteReason => CategoriesError ?? TagsError ?? LanguageError ?? DescriptionError;
    public int DescriptionLength => Description.Trim().EnumerateRunes().Count();
    public string DescriptionCount => $"{DescriptionLength} / 200";

    private NetworkLanguageChoice? FindLanguage(string? text)
    {
        var query = text?.Trim();
        return Languages.FirstOrDefault(language =>
            string.Equals(language.Code, query, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(language.Caption, query, StringComparison.OrdinalIgnoreCase));
    }

    partial void OnLanguageChanged(string value)
    {
        if (!_editingLanguageInput) UpdateLanguageDisplay();
    }

    public void CommitLanguageInput()
    {
        var code = FindLanguage(LanguageInput)?.Code ?? LanguageInput.Trim().ToLowerInvariant();
        Language = code;
        UpdateLanguageDisplay();
    }

    public void RestoreLanguage(string code)
    {
        Language = code;
        UpdateLanguageDisplay();
    }

    private void UpdateLanguageDisplay() =>
        SetProperty(ref _languageInput, FindLanguage(Language)?.Caption ?? Language, nameof(LanguageInput));

    public void Apply(NetworkOptionsDto options)
    {
        Categories = options.Categories;
        Tags = options.Tags;
        Language = options.Language;
        Description = options.Description;
    }

    private static string[] Split(string input) =>
        input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void OnChoiceChanged()
    {
        if (!_refreshing)
            Categories = string.Join(",", Choices.Where(choice => choice.Selected).Select(choice => choice.Id));
    }

    partial void OnCategoriesChanged(string value)
    {
        _refreshing = true;
        try
        {
            var ids = Split(value);
            foreach (var choice in Choices)
            {
                choice.Selected = ids.Contains(choice.Id);
                choice.CanSelect = choice.Selected || ids.Length < 3;
            }
        }
        finally { _refreshing = false; }
        NotifyChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Tags) or nameof(Language) or nameof(Description))
            NotifyChanged();

        base.OnPropertyChanged(e);
    }

    private void NotifyChanged()
    {
        foreach (var name in new[] { nameof(IncompleteReason), nameof(CategoriesError), nameof(TagsError),
                     nameof(LanguageError), nameof(DescriptionError), nameof(DescriptionLength), nameof(DescriptionCount) })
            OnPropertyChanged(name);
        _changed();
    }
}

/// <summary>Shows a language name and its code in the searchable list.</summary>
public sealed record NetworkLanguageChoice(string Code, string Name, string EnglishName, string RussianName)
{
    internal static IReadOnlyList<NetworkLanguageChoice> All { get; } = LoadLanguages();

    public string Caption => $"{Name} ({Code})";
    public bool Matches(string text) => Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        EnglishName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        RussianName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Code.Contains(text, StringComparison.OrdinalIgnoreCase);
    public override string ToString() => Caption;

    private static NetworkLanguageChoice[] LoadLanguages()
    {
        // DisplayName uses the current UI culture. Read Russian aliases once without changing Rokat's language.
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            return CultureInfo.GetCultures(CultureTypes.NeutralCultures)
                .Where(culture => culture.Name.Length > 0 && culture.NativeName.Length > 0 &&
                                  culture.TwoLetterISOLanguageName.Length is 2 or 3 &&
                                  culture.TwoLetterISOLanguageName.All(char.IsAsciiLetter))
                .OrderBy(culture => culture.Name.Length)
                .DistinctBy(culture => culture.TwoLetterISOLanguageName)
                .Select(culture => new NetworkLanguageChoice(culture.TwoLetterISOLanguageName,
                    char.ToUpperInvariant(culture.NativeName[0]) + culture.NativeName[1..],
                    culture.EnglishName, culture.DisplayName))
                .OrderBy(language => language.Name, StringComparer.CurrentCulture)
                .ToArray();
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }
}

/// <summary>Offers a localized category and keeps selected choices available at the three-category limit.</summary>
public sealed partial class NetworkCategoryChoice(string id, Action changed) : ObservableObject
{
    public string Id => id;
    public TextValue Caption => TextValue.Resource("DiscoveryCategory_" + id);
    [ObservableProperty] public partial bool Selected { get; set; }
    [ObservableProperty] public partial bool CanSelect { get; internal set; } = true;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Selected)) changed();
        base.OnPropertyChanged(e);
    }
}
