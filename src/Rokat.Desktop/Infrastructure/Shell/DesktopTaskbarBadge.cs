using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Serilog;
using Serilog.Events;
using WindowsTaskbarOverlay = Rokat.Platform.Windows.Notifications.WindowsTaskbarOverlay;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Displays the unread notification count after Windows creates the main window's taskbar button.</summary>
internal sealed class DesktopTaskbarBadge : IDisposable
{
    private const int IconSize = 16;
    private readonly Window _window;
    private readonly ViewModels.Shell.MainWindowViewModel _viewModel;
    private readonly ILogger? _logger;
    private readonly uint _buttonCreatedMessage;
    private nint _taskbarWindow;
    private bool _hasOverlay;
    private bool _updateScheduled;
    private bool _disposed;

    public DesktopTaskbarBadge(Window window, ViewModels.Shell.MainWindowViewModel viewModel, ILogger? logger)
    {
        _window = window;
        _viewModel = viewModel;
        _logger = logger;
        _buttonCreatedMessage = WindowsTaskbarOverlay.RegisterButtonCreatedMessage();
        if (_buttonCreatedMessage == 0) return;

        Win32Properties.AddWndProcHookCallback(window, ObserveWindowMessage);
        window.ScalingChanged += OnAppearanceChanged;
        window.ActualThemeVariantChanged += OnAppearanceChanged;
        viewModel.PropertyChanged += OnViewModelChanged;
    }

    private nint ObserveWindowMessage(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != _buttonCreatedMessage) return 0;
        _taskbarWindow = window;
        _hasOverlay = false;
        ScheduleUpdate();

        return 0;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModels.Shell.MainWindowViewModel.NotificationUnreadCount)) ScheduleUpdate();
    }

    private void OnAppearanceChanged(object? sender, EventArgs args) => ScheduleUpdate();

    private void ScheduleUpdate()
    {
        if (_disposed || _taskbarWindow == 0 || _updateScheduled) return;
        _updateScheduled = true;
        Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
    }

    private void Update()
    {
        _updateScheduled = false;
        if (_disposed || !_window.IsVisible) return;

        var count = _viewModel.NotificationUnreadCount;
        try
        {
            if (count == 0)
            {
                if (_hasOverlay && WindowsTaskbarOverlay.TrySet(_taskbarWindow, [], null)) _hasOverlay = false;
                return;
            }

            if (WindowsTaskbarOverlay.TrySet(_taskbarWindow, RenderBadge(count), string.Empty)) _hasOverlay = true;
        }
        catch (Exception exception)
        {
            _logger?.WriteSafeFailure(exception, "DesktopTaskbarBadge", LogEventLevel.Debug);
        }
    }

    private byte[] RenderBadge(long count)
    {
        var label = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        var scaling = _window.RenderScaling;
        var pixels = (int)Math.Round(IconSize * scaling);
        using var bitmap =
            new RenderTargetBitmap(new PixelSize(pixels, pixels), new Vector(96 * scaling, 96 * scaling));
        var background = _window.TryFindResource("RokatAccentBrush", out var accent) && accent is IBrush accentBrush
            ? accentBrush
            : Brushes.MediumPurple;
        var foreground = _window.TryFindResource("RokatAccentForegroundBrush", out var text) && text is IBrush textBrush
            ? textBrush
            : Brushes.Black;
        using var layout = new TextLayout(label, new Typeface(_window.FontFamily, weight: FontWeight.Bold),
            label.Length == 3 ? 8 : 10, foreground);
        using (var context = bitmap.CreateDrawingContext())
        {
            context.DrawRectangle(background, null, new Rect(0, 2, IconSize, 12), 6, 6);
            layout.Draw(context, new Point((IconSize - layout.Width) / 2, (IconSize - layout.Height) / 2));
        }

        using var png = new MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        return png.ToArray();
    }

    public void Dispose()
    {
        if (_disposed || _buttonCreatedMessage == 0) return;
        _disposed = true;
        Win32Properties.RemoveWndProcHookCallback(_window, ObserveWindowMessage);
        _window.ScalingChanged -= OnAppearanceChanged;
        _window.ActualThemeVariantChanged -= OnAppearanceChanged;
        _viewModel.PropertyChanged -= OnViewModelChanged;
    }
}
