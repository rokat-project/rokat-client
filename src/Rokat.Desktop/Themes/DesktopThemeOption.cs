using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Themes;

/// <summary>Loads a complete application palette and exposes its own colors for the theme preview.</summary>
public sealed class DesktopThemeOption(
    string id,
    string name,
    TextValue description,
    ThemeVariant variant,
    string? paletteName = null)
{
    private readonly string _paletteName = paletteName ?? name;
    private IReadOnlyDictionary<string, IBrush>? _previewBrushes;
    private readonly ConditionalWeakTable<Application, WeakReference<ThemePaletteStyles>> _applicationPalettes = new();

    public string Id { get; } = id;
    public string Name { get; } = name;
    public TextValue Description { get; } = description;
    public ThemeVariant Variant { get; } = variant;

    public bool IsDark => Variant == ThemeVariant.Dark || Variant.InheritVariant == ThemeVariant.Dark;

    public static ThemeVariant AuriVariant { get; } = new("Auri", ThemeVariant.Dark);
    public static ThemeVariant NagiVariant { get; } = new("Nagi", ThemeVariant.Dark);
    public static ThemeVariant VeyraVariant { get; } = new("Veyra", ThemeVariant.Dark);
    public static ThemeVariant SilexVariant { get; } = new("Silex", ThemeVariant.Dark);
    public static ThemeVariant UmbraVariant { get; } = new("Umbra", ThemeVariant.Dark);
    public static ThemeVariant NivaVariant { get; } = new("Niva", ThemeVariant.Light);
    public static ThemeVariant IonoVariant { get; } = new("Iono", ThemeVariant.Dark);
    public static ThemeVariant SootVariant { get; } = new("Soot", ThemeVariant.Dark);
    public static ThemeVariant NoxVariant { get; } = new("Nox", ThemeVariant.Dark);
    public static ThemeVariant LioraVariant { get; } = new("Liora", ThemeVariant.Light);
    public static ThemeVariant SereinVariant { get; } = new("Serein", ThemeVariant.Dark);
    public static ThemeVariant ClassicLightVariant { get; } = new("ClassicLight", ThemeVariant.Light);
    public static ThemeVariant ClassicDarkVariant { get; } = new("ClassicDark", ThemeVariant.Dark);
    public static ThemeVariant RokatDawnVariant { get; } = new("RokatDawn", ThemeVariant.Light);
    public static ThemeVariant RokatDuskVariant { get; } = new("RokatDusk", ThemeVariant.Dark);

    public static DesktopThemeOption Auri { get; } = new(
        "auri", "Auri", TextValue.Resource("ThemeAuriDescription"), AuriVariant);

    public static DesktopThemeOption Nagi { get; } = new(
        "nagi", "Nagi", TextValue.Resource("ThemeNagiDescription"), NagiVariant);

    public static DesktopThemeOption Veyra { get; } = new(
        "veyra", "Veyra", TextValue.Resource("ThemeVeyraDescription"), VeyraVariant);

    public static DesktopThemeOption Silex { get; } = new(
        "silex", "Silex", TextValue.Resource("ThemeSilexDescription"), SilexVariant);

    public static DesktopThemeOption Umbra { get; } = new(
        "umbra", "Umbra", TextValue.Resource("ThemeUmbraDescription"), UmbraVariant);

    public static DesktopThemeOption Niva { get; } = new(
        "niva", "Niva", TextValue.Resource("ThemeNivaDescription"), NivaVariant);

    public static DesktopThemeOption Iono { get; } = new(
        "iono", "Iono", TextValue.Resource("ThemeIonoDescription"), IonoVariant);

    public static DesktopThemeOption Soot { get; } = new(
        "soot", "Soot", TextValue.Resource("ThemeSootDescription"), SootVariant);

    public static DesktopThemeOption Nox { get; } = new(
        "nox", "Nox", TextValue.Resource("ThemeNoxDescription"), NoxVariant);

    public static DesktopThemeOption Liora { get; } = new(
        "liora", "Liora", TextValue.Resource("ThemeLioraDescription"), LioraVariant);

    public static DesktopThemeOption Serein { get; } = new(
        "serein", "Serein", TextValue.Resource("ThemeSereinDescription"), SereinVariant);

    public static DesktopThemeOption ClassicLight { get; } = new(
        "classic-light", "Classic Light", TextValue.Resource("ThemeClassicLightDescription"), ClassicLightVariant,
        "ClassicLight");

    public static DesktopThemeOption ClassicDark { get; } = new(
        "classic-dark", "Classic Dark", TextValue.Resource("ThemeClassicDarkDescription"), ClassicDarkVariant,
        "ClassicDark");

    public static DesktopThemeOption RokatDawn { get; } = new(
        "rokat-dawn", "Rokat Dawn", TextValue.Resource("ThemeRokatDawnDescription"), RokatDawnVariant,
        "RokatDawn");

    public static DesktopThemeOption RokatDusk { get; } = new(
        "rokat-dusk", "Rokat Dusk", TextValue.Resource("ThemeRokatDuskDescription"), RokatDuskVariant,
        "RokatDusk");

    public static IReadOnlyList<DesktopThemeOption> All { get; } =
    [
        RokatDawn, RokatDusk, ClassicLight, ClassicDark,
        Auri, Nagi, Veyra, Silex, Umbra, Niva, Iono, Soot, Nox, Liora, Serein
    ];

    internal static DesktopThemeOption FromId(string id)
    {
        foreach (var theme in All)
        {
            if (theme.Id == id) return theme;
        }

        return Nox;
    }

    public IBrush PreviewWindow => PreviewBrush("RokatWindowBrush");
    public IBrush PreviewPanel => PreviewBrush("RokatPanelBrush");
    public IBrush PreviewInset => PreviewBrush("RokatInsetBrush");
    public IBrush PreviewInputBorder => PreviewBrush("RokatInputBorderBrush");
    public IBrush PreviewInput => PreviewBrush("RokatInputBrush");
    public IBrush PreviewChat => PreviewBrush("RokatChatSurfaceBrush");
    public IBrush PreviewText => PreviewBrush("RokatTextBrush");
    public IBrush PreviewMuted => PreviewBrush("RokatMutedBrush");
    public IBrush PreviewAccent => PreviewBrush("RokatAccentBrush");
    public IBrush PreviewBorder => PreviewBrush("RokatBorderBrush");
    public IBrush PreviewHover => PreviewBrush("RokatHoverBrush");
    public IBrush PreviewSelection => PreviewBrush("RokatSelectedBrush");

    internal void Apply(Application application)
    {
        var previous = application.Styles.OfType<ThemePaletteStyles>().FirstOrDefault();
        ThemePaletteStyles palette;
        if (previous?.PaletteName == _paletteName)
        {
            palette = previous;
        }
        else
        {
            var cached = _applicationPalettes.GetValue(application,
                _ => new WeakReference<ThemePaletteStyles>(CreatePalette()));
            if (!cached.TryGetTarget(out palette!))
            {
                palette = CreatePalette();
                cached.SetTarget(palette);
            }
        }

        // Fluent reads its non-accent colors once. Replace the complete palette style so
        // templates and their static brush aliases switch alongside dynamic shell resources.
        if (!ReferenceEquals(previous, palette))
        {
            if (previous is null) application.Styles.Insert(0, palette);
            else application.Styles[application.Styles.IndexOf(previous)] = palette;
        }

        // Invalidate theme-dependent resources even when both palettes inherit Dark.
        application.RequestedThemeVariant = Variant;
    }

    private IBrush PreviewBrush(string key)
    {
        return (_previewBrushes ??= LoadPreviewBrushes())[key];
    }

    private Dictionary<string, IBrush> LoadPreviewBrushes()
    {
        var resources = CreatePalette().Resources;
        string[] keys =
        [
            "RokatWindowBrush", "RokatPanelBrush", "RokatInsetBrush", "RokatInputBorderBrush",
            "RokatInputBrush", "RokatChatSurfaceBrush", "RokatTextBrush", "RokatMutedBrush",
            "RokatAccentBrush", "RokatBorderBrush", "RokatHoverBrush", "RokatSelectedBrush"
        ];
        return keys.ToDictionary(key => key,
            key => resources.TryGetResource(key, Variant, out var resource) && resource is IBrush brush
                ? brush
                : throw new InvalidOperationException($"Theme '{Id}' is missing preview resource '{key}'."));
    }

    private ThemePaletteStyles CreatePalette()
    {
        return _paletteName switch
        {
            "Auri" => new AuriPaletteStyles(),
            "Nagi" => new NagiPaletteStyles(),
            "Veyra" => new VeyraPaletteStyles(),
            "Silex" => new SilexPaletteStyles(),
            "Umbra" => new UmbraPaletteStyles(),
            "Niva" => new NivaPaletteStyles(),
            "Iono" => new IonoPaletteStyles(),
            "Soot" => new SootPaletteStyles(),
            "Nox" => new NoxPaletteStyles(),
            "Liora" => new LioraPaletteStyles(),
            "Serein" => new SereinPaletteStyles(),
            "ClassicLight" => new ClassicLightPaletteStyles(),
            "ClassicDark" => new ClassicDarkPaletteStyles(),
            "RokatDawn" => new RokatDawnPaletteStyles(),
            "RokatDusk" => new RokatDuskPaletteStyles(),
            _ => throw new InvalidOperationException($"Unknown theme palette '{_paletteName}'.")
        };
    }
}

/// <summary>Provides a compile-time loaded style graph for an individual application palette.</summary>
public abstract class ThemePaletteStyles(string paletteName) : Styles
{
    public string PaletteName { get; } = paletteName;
}

public class AuriPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Auri palette from its compiled XAML.</summary>
    public AuriPaletteStyles() : base("Auri") => AvaloniaXamlLoader.Load(this);
}

internal class NagiPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Nagi palette from its compiled XAML.</summary>
    public NagiPaletteStyles() : base("Nagi") => AvaloniaXamlLoader.Load(this);
}

internal class VeyraPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Veyra palette from its compiled XAML.</summary>
    public VeyraPaletteStyles() : base("Veyra") => AvaloniaXamlLoader.Load(this);
}

internal class SilexPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Silex palette from its compiled XAML.</summary>
    public SilexPaletteStyles() : base("Silex") => AvaloniaXamlLoader.Load(this);
}

internal class UmbraPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Umbra palette from its compiled XAML.</summary>
    public UmbraPaletteStyles() : base("Umbra") => AvaloniaXamlLoader.Load(this);
}

internal class NivaPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Niva palette from its compiled XAML.</summary>
    public NivaPaletteStyles() : base("Niva") => AvaloniaXamlLoader.Load(this);
}

internal class IonoPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Iono palette from its compiled XAML.</summary>
    public IonoPaletteStyles() : base("Iono") => AvaloniaXamlLoader.Load(this);
}

internal class SootPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Soot palette from its compiled XAML.</summary>
    public SootPaletteStyles() : base("Soot") => AvaloniaXamlLoader.Load(this);
}

internal class NoxPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Nox palette from its compiled XAML.</summary>
    public NoxPaletteStyles() : base("Nox") => AvaloniaXamlLoader.Load(this);
}

internal class LioraPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Liora palette from its compiled XAML.</summary>
    public LioraPaletteStyles() : base("Liora") => AvaloniaXamlLoader.Load(this);
}

internal class SereinPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Serein palette from its compiled XAML.</summary>
    public SereinPaletteStyles() : base("Serein") => AvaloniaXamlLoader.Load(this);
}

internal class ClassicLightPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Classic Light palette from its compiled XAML.</summary>
    public ClassicLightPaletteStyles() : base("ClassicLight") => AvaloniaXamlLoader.Load(this);
}

internal class ClassicDarkPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Classic Dark palette from its compiled XAML.</summary>
    public ClassicDarkPaletteStyles() : base("ClassicDark") => AvaloniaXamlLoader.Load(this);
}

internal class RokatDawnPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Rokat Dawn palette from its compiled XAML.</summary>
    public RokatDawnPaletteStyles() : base("RokatDawn") => AvaloniaXamlLoader.Load(this);
}

internal class RokatDuskPaletteStyles : ThemePaletteStyles
{
    /// <summary>Loads the Rokat Dusk palette from its compiled XAML.</summary>
    public RokatDuskPaletteStyles() : base("RokatDusk") => AvaloniaXamlLoader.Load(this);
}
