using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Shares a role-derived nickname color across messages, member rows and voice participants.</summary>
public sealed partial class RoleNicknameAppearance : ObservableObject
{
    [ObservableProperty] public partial string? Color { get; internal set; }

    public static string? Resolve(IEnumerable<MemberRoleDto> roles)
    {
        return roles
            .Where(role => !string.IsNullOrWhiteSpace(role.Color)).OrderBy(role => role.Position)
            .ThenBy(role => role.Id)
            .Select(role => role.Color).FirstOrDefault();
    }
}

/// <summary>Applies readable nickname colors and follows the active theme without changing saved role colors.</summary>
public sealed class RoleNicknameColor : AvaloniaObject
{
    public static readonly AttachedProperty<string?> ValueProperty =
        AvaloniaProperty.RegisterAttached<RoleNicknameColor, StyledElement, string?>("Value");

    private static readonly ConditionalWeakTable<StyledElement, ThemeBinding> Bindings = new();

    static RoleNicknameColor()
    {
        ValueProperty.Changed.AddClassHandler<StyledElement>((element, _) =>
            Bindings.GetValue(element, target => new ThemeBinding(target)).Apply());
    }

    public static string? GetValue(StyledElement element)
    {
        return element.GetValue(ValueProperty);
    }

    public static void SetValue(StyledElement element, string? value)
    {
        element.SetValue(ValueProperty, value);
    }

    /// <summary>Replaces the foreground resource subscription whenever a nickname color changes.</summary>
    private sealed class ThemeBinding(StyledElement element)
    {
        private static readonly string[] BackgroundKeys =
        [
            "RokatPanelBrush", "RokatChatSurfaceBrush", "RokatSelectedBrush", "RokatSurfaceBrush",
            "RokatInputBrush", "RokatPopupBrush", "RokatHoverBrush", "RokatPressedBrush"
        ];

        private IDisposable? _theme;

        public void Apply()
        {
            _theme?.Dispose();
            var hasColor = Color.TryParse(GetValue(element), out var color);
            _theme = element.Bind(TextElement.ForegroundProperty, element.GetResourceObservable("RokatTextBrush",
                fallback => hasColor && IsReadable(color) ? new SolidColorBrush(color) : fallback));
        }

        private bool IsReadable(Color color)
        {
            if (!element.TryFindResource("RokatPanelBrush", element.ActualThemeVariant, out var panel) ||
                panel is not ISolidColorBrush panelBrush)
                return false;
            foreach (var key in BackgroundKeys)
            {
                if (!element.TryFindResource(key, element.ActualThemeVariant, out var resource) ||
                    resource is not ISolidColorBrush brush)
                    return false;
                var alpha = brush.Color.A / 255d * brush.Opacity;
                var background = Color.FromRgb(
                    (byte)Math.Round(brush.Color.R * alpha + panelBrush.Color.R * (1 - alpha)),
                    (byte)Math.Round(brush.Color.G * alpha + panelBrush.Color.G * (1 - alpha)),
                    (byte)Math.Round(brush.Color.B * alpha + panelBrush.Color.B * (1 - alpha)));
                if (ColorContrast.Ratio(color, background) < 4.5)
                    return false;
            }

            return true;
        }
    }
}
