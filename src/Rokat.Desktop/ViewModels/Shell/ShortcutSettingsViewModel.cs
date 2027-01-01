using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Exposes the desktop shortcuts in the order and groups shown in settings.</summary>
internal sealed partial class ShortcutSettingsViewModel : ObservableObject
{
    public IReadOnlyList<ShortcutSettingsGroup> Groups { get; } = (ShortcutSettingsGroup[])[.. ShortcutCatalog.All.Values
        .Where(definition => definition.IsConfigurable)
        .GroupBy(definition => definition.Group)
        .Select(group => new ShortcutSettingsGroup(
            TextValue.Resource(group.Key == ShortcutGroup.General ? "UiGeneral" : $"ShortcutGroup{group.Key}"),
            (ShortcutSettingRow[])[.. group.Select(definition => new ShortcutSettingRow(definition))]))];

    public IReadOnlyList<TextValue> Categories => [TextValue.Resource("UiAll"), .. Groups.Select(group => group.Title)];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleGroups))]
    public partial int SelectedCategoryIndex { get; set; }

    public IReadOnlyList<ShortcutSettingsGroup> VisibleGroups =>
        SelectedCategoryIndex > 0 && SelectedCategoryIndex <= Groups.Count ? [Groups[SelectedCategoryIndex - 1]] : Groups;

    public void RefreshAvailability()
    {
        foreach (var row in Groups.SelectMany(group => group.Rows))
            row.RefreshAvailability();
    }
}

internal sealed record ShortcutSettingsGroup(TextValue Title, IReadOnlyList<ShortcutSettingRow> Rows);

/// <summary>Presents a shortcut's saved keys and the result of its last edit.</summary>
internal sealed partial class ShortcutSettingRow(ShortcutDefinition definition) : ObservableObject
{
    [ObservableProperty] public partial TextValue? Error { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyLabels))]
    public partial TextValue Display { get; private set; } =
        TextValue.Raw(ShortcutBindings.GetDisplay(definition.Action));
    [ObservableProperty] public partial bool CanReset { get; private set; } = ShortcutBindings.HasOverride(definition.Action);
    [ObservableProperty]
    public partial TextValue? AvailabilityWarning { get; private set; } =
        ShortcutBindings.GetAvailabilityWarning(definition.Action);

    public IReadOnlyList<TextValue> KeyLabels => Display.Literal is { } keys
        ? (TextValue[])[.. keys.Split(" + ").Select(key => TextValue.Raw(key))]
        : [Display];

    public TextValue Label { get; } = definition.Label;

    public void RefreshAvailability() =>
        AvailabilityWarning = ShortcutBindings.GetAvailabilityWarning(definition.Action);

    public void ShowCapture(IReadOnlyCollection<Key> keys) => Display = keys.Count == 0
        ? TextValue.Resource("ShortcutRecording")
        : TextValue.Raw(ShortcutBindings.Format(keys));

    public void Begin()
    {
        Error = null;
        ShowCapture([]);
    }

    public void Finish(IReadOnlyCollection<Key> keys)
    {
        Error = ShortcutBindings.Assign(definition.Action, keys);
        Refresh();
    }

    public void Reset()
    {
        Error = ShortcutBindings.Reset(definition.Action);
        Refresh();
    }

    public void Refresh()
    {
        Display = TextValue.Raw(ShortcutBindings.GetDisplay(definition.Action));
        CanReset = ShortcutBindings.HasOverride(definition.Action);
    }
}
