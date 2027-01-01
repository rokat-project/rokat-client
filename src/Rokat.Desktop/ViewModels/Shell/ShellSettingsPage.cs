using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Maps the settings route to its title, falling back to General.</summary>
internal readonly record struct ShellSettingsPage(string Tab, string ResourceKey)
{
    public TextValue Title => TextValue.Resource(ResourceKey);

    public static ShellSettingsPage FromTab(string? tab) => tab switch
    {
        "about" => new ShellSettingsPage(tab, "SettingsAbout"),
        "profile" => new ShellSettingsPage(tab, "UiProfile"),
        "interface" => new ShellSettingsPage(tab, "SettingsInterface"),
        "sound" => new ShellSettingsPage(tab, "SettingsSound"),
        "binds" => new ShellSettingsPage(tab, "SettingsBinds"),
        "games" => new ShellSettingsPage(tab, "SettingsGames"),
        "notifications" => new ShellSettingsPage(tab, "SettingsDesktopNotifications"),
        "devices" => new ShellSettingsPage(tab, "UiDevices"),
        _ => new ShellSettingsPage("general", "UiGeneral")
    };
}
