using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Edits and applies the desktop theme, motion and readability preferences.</summary>
public sealed partial class InterfaceSettingsViewModel : ObservableObject
{
    private readonly DesktopShellPreferences _preferences;
    private readonly Action<DesktopAppearanceChange> _appearanceChanged;

    internal InterfaceSettingsViewModel(DesktopShellPreferences preferences,
        Action<DesktopAppearanceChange> appearanceChanged)
    {
        _preferences = preferences;
        _appearanceChanged = appearanceChanged;
    }

    public IReadOnlyList<DesktopThemeOption> LightThemeOptions { get; } =
        (DesktopThemeOption[])[.. DesktopThemeOption.All.Where(theme => !theme.IsDark)];

    public IReadOnlyList<DesktopThemeOption> DarkThemeOptions { get; } =
        (DesktopThemeOption[])[.. DesktopThemeOption.All.Where(theme => theme.IsDark)];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleThemes))]
    [NotifyPropertyChangedFor(nameof(SelectedVisibleTheme))]
    public partial int ThemeFilterIndex { get; set; }

    public IReadOnlyList<DesktopThemeOption> VisibleThemes => ThemeFilterIndex switch
    {
        1 => DarkThemeOptions,
        2 => LightThemeOptions,
        _ => DesktopThemeOption.All
    };

    public DesktopThemeOption SelectedTheme => DesktopThemeOption.FromId(_preferences.ThemeId);
    public TextValue SelectedThemeStatus => TextValue.Resource("SettingsSelectedTheme", SelectedTheme.Name);

    public DesktopThemeOption? SelectedVisibleTheme
    {
        get => VisibleThemes.Contains(SelectedTheme) ? SelectedTheme : null;
        set
        {
            if (value is not null) SelectTheme(value);
        }
    }

    private void SelectTheme(DesktopThemeOption theme)
    {
        if (!DesktopThemeOption.All.Contains(theme) || ReferenceEquals(SelectedTheme, theme)) return;
        _preferences.ThemeId = theme.Id;
        _appearanceChanged(DesktopAppearanceChange.Theme);
        _preferences.Save();
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(SelectedThemeStatus));
        OnPropertyChanged(nameof(SelectedVisibleTheme));
    }

    public bool AnimationsEnabled
    {
        get => _preferences.AnimationsEnabled;
        set
        {
            if (_preferences.AnimationsEnabled == value) return;
            _preferences.AnimationsEnabled = value;
            _appearanceChanged(DesktopAppearanceChange.Animations);
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public int ElementCornerRadius
    {
        get => _preferences.ElementCornerRadius;
        set
        {
            var radius = Math.Clamp(value, 0, DesktopShellPreferences.MaximumElementCornerRadius);
            if (_preferences.ElementCornerRadius == radius) return;
            _preferences.ElementCornerRadius = radius;
            _appearanceChanged(DesktopAppearanceChange.CornerRadius);
            _preferences.ScheduleSave();
            OnPropertyChanged();
        }
    }

    public bool AutomaticUiScalingEnabled
    {
        get => _preferences.AutomaticUiScalingEnabled;
        set
        {
            if (_preferences.AutomaticUiScalingEnabled == value) return;
            _preferences.AutomaticUiScalingEnabled = value;
            if (value)
            {
                ResetManualScaling();
                _appearanceChanged(DesktopAppearanceChange.Readability);
            }

            _appearanceChanged(DesktopAppearanceChange.AutomaticScaling);
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public int UiTextScalePercent
    {
        get => _preferences.UiTextScalePercent;
        set
        {
            var percent = Math.Clamp(value, 80, 140);
            if (UiTextScalePercent == percent) return;
            _preferences.UiTextScalePercent = percent;
            SaveScale(nameof(UiTextScaleText));
        }
    }

    public int ChatTextScalePercent
    {
        get => _preferences.ChatTextScalePercent;
        set
        {
            var percent = Math.Clamp(value, 80, 160);
            if (ChatTextScalePercent == percent) return;
            _preferences.ChatTextScalePercent = percent;
            SaveScale(nameof(ChatTextScaleText));
        }
    }

    public int IconScalePercent
    {
        get => _preferences.IconScalePercent;
        set
        {
            var percent = Math.Clamp(value, 80, 140);
            if (IconScalePercent == percent) return;
            _preferences.IconScalePercent = percent;
            SaveScale(nameof(IconScaleText));
        }
    }

    public int SpacingScalePercent
    {
        get => _preferences.SpacingScalePercent;
        set
        {
            var percent = Math.Clamp(value, 80, 130);
            if (SpacingScalePercent == percent) return;
            _preferences.SpacingScalePercent = percent;
            SaveScale(nameof(SpacingScaleText));
        }
    }

    public string UiTextScaleText => $"{UiTextScalePercent}%";
    public string ChatTextScaleText => $"{ChatTextScalePercent}%";
    public string IconScaleText => $"{IconScalePercent}%";
    public string SpacingScaleText => $"{SpacingScalePercent}%";

    private void SaveScale(string label, [System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        _appearanceChanged(DesktopAppearanceChange.ScheduledReadability);
        _preferences.ScheduleSave();
        OnPropertyChanged(property);
        OnPropertyChanged(label);
    }

    [RelayCommand]
    private void ResetReadability()
    {
        AutomaticUiScalingEnabled = true;
        ResetManualScaling();
        ElementCornerRadius = DesktopShellPreferences.DefaultElementCornerRadius;
    }

    private void ResetManualScaling()
    {
        UiTextScalePercent = 100;
        ChatTextScalePercent = 100;
        IconScalePercent = 100;
        SpacingScalePercent = 100;
    }
}
