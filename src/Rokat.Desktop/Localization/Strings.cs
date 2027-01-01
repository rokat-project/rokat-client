using System.Globalization;
using System.Resources;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Core.Localization;

namespace Rokat.Desktop.Localization;

/// <summary>Resolves desktop resources and announces an in-place UI language change.</summary>
public static class Strings
{
    private static readonly ResourceManager Manager = new("Rokat.Desktop.Localization.Strings",
        typeof(Strings).Assembly);

    internal static IMessenger CultureMessenger { get; } = new WeakReferenceMessenger();
    public static LanguageBindingSource BindingSource { get; } = new();

    public static CultureInfo Culture
    {
        get => BindingSource.Culture;
        set => BindingSource.Culture = value;
    }

    internal static CultureInfo DefaultCulture(CultureInfo systemCulture) =>
        CultureInfo.GetCultureInfo(ClientLanguage.Normalize(systemCulture.Name));

    public static string Get(string key)
    {
        return Resolve(Manager, key, Culture);
    }

    internal static string Resolve(ResourceManager manager, string key, CultureInfo culture) =>
        manager.GetString(key, culture) ?? manager.GetString(key, CultureInfo.GetCultureInfo(ClientLanguage.Default)) ?? key;

    internal sealed record CultureChangedMessage;
}

/// <summary>Supplies a stable observable culture dependency for localized multi-bindings.</summary>
public sealed class LanguageBindingSource : ObservableObject
{
    internal LanguageBindingSource() { }

    public CultureInfo Culture
    {
        get;
        internal set
        {
            var culture = Strings.DefaultCulture(value);
            if (field.Equals(culture)) return;
            field = culture;
            OnPropertyChanged();
            Strings.CultureMessenger.Send(new Strings.CultureChangedMessage());
        }
    } = Strings.DefaultCulture(CultureInfo.CurrentUICulture);
}
