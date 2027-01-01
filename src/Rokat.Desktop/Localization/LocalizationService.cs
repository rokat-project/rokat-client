using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Client.Core.Localization;

namespace Rokat.Desktop.Localization;

/// <summary>Resolves resource descriptions and supplies a single observable language dependency to views.</summary>
public sealed class LocalizationService : ObservableObject
{
    private readonly LanguageBindingSource _source = Strings.BindingSource;

    public static LocalizationService Current { get; } = new();

    private LocalizationService()
    {
        var language = Environment.GetEnvironmentVariable("ROKAT_LOAD_LANGUAGE");
        _source.Culture = CultureInfo.GetCultureInfo(LanguagePreferences.Resolve(language, CultureInfo.CurrentUICulture));
        Strings.CultureMessenger.Register<LocalizationService, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
    }

    private void OnCultureChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
        return;

        void Refresh()
        {
            OnPropertyChanged(nameof(Culture));
            OnPropertyChanged(nameof(Language));
            OnPropertyChanged(nameof(LanguageIndex));
        }
    }

    public CultureInfo Culture => _source.Culture;

    public int LanguageIndex
    {
        get => Language == "ru" ? 0 : 1;
        set
        {
            if (value is 0 or 1) Language = value == 0 ? "ru" : "en";
        }
    }

    public string Language
    {
        get => Culture.TwoLetterISOLanguageName;
        set
        {
            if (ClientLanguage.TryNormalize(value) is not { } supported) return;
            if (supported == Language) return;
            _source.Culture = CultureInfo.GetCultureInfo(supported);
            ConfirmLanguage();
        }
    }

    // Selection of the already active OS-derived tile is an explicit choice too.
    internal void ConfirmLanguage()
    {
        if (DesktopProfileFiles.IsOpen) LanguagePreferences.Save(Language);
    }

    public void ReloadLanguage()
    {
        var language = Environment.GetEnvironmentVariable("ROKAT_LOAD_LANGUAGE");
        var supported = string.IsNullOrWhiteSpace(language) ? LanguagePreferences.Load() : ClientLanguage.Normalize(language);
        if (supported != Language) _source.Culture = CultureInfo.GetCultureInfo(supported);
    }

    public string Render(object? value)
    {
        if (value is not TextValue text)
            return (value is IFormattable formatted ? formatted.ToString(null, Culture) : value?.ToString()) ?? "";
        if (text.PatternKey is { } pattern && text.Arguments[0] is DateTime date)
            return date.ToString(Strings.Get(pattern), Culture);
        var template = text.ResourceKey is { } key ? Strings.Get(key) : text.Literal ?? "";
        if (text.ResourceKey == template && text.FallbackKey is { } fallback) template = Strings.Get(fallback);
        if (text.Arguments.Count == 0) return template;
        return string.Format(Culture, template,
            text.Arguments.Select(argument => argument is TextValue ? Render(argument) : argument).ToArray());
    }
}
