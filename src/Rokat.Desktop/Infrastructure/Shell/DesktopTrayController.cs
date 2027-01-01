using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Handles tray actions and keeps connections active while the window is hidden.</summary>
internal sealed class DesktopTrayController : IDisposable
{
    private readonly Window _window;
    private readonly Action _shutdown;
    private readonly IMessenger _messenger;
    private readonly Func<Task>? _exitAction;
    private readonly Func<Task<bool>>? _confirmExit;
    private readonly Func<bool>? _closeApplicationOnWindowClose;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _openItem;
    private NativeMenuItem? _exitItem;
    private NativeMenuItem? _voiceItem;
    private string? _currentVoice;
    private bool _allowWindowClose;
    private bool _exitRequested;
    private bool _disposed;

    public DesktopTrayController(Window window, Action shutdown,
        IMessenger messenger, Func<Task>? exitAction = null, Func<bool>? closeApplicationOnWindowClose = null,
        Func<Task<bool>>? confirmExit = null)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _shutdown = shutdown ?? throw new ArgumentNullException(nameof(shutdown));
        _messenger = messenger;
        _exitAction = exitAction;
        _confirmExit = confirmExit;
        _closeApplicationOnWindowClose = closeApplicationOnWindowClose;
        Strings.CultureMessenger.Register<DesktopTrayController, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        _messenger.Register<DesktopTrayController, ShowDesktopWindowRequest>(this,
            static (recipient, _) => recipient.ShowWindow());
    }

    public void Initialize()
    {
        if (_trayIcon is not null) return;

        var menu = new NativeMenu();
        _openItem = new NativeMenuItem { Icon = CreateMenuIcon(LucideIconKind.AppWindow) };
        _openItem.Click += (_, _) => ShowWindow();
        _exitItem = new NativeMenuItem { Icon = CreateMenuIcon(LucideIconKind.Power) };
        _exitItem.Click += (_, _) => Exit();
        _voiceItem = new NativeMenuItem
        {
            Icon = CreateMenuIcon(LucideIconKind.Headphones),
            IsEnabled = false
        };
        RefreshLabels();
        menu.Items.Add(_openItem);
        menu.Items.Add(_voiceItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_exitItem);

        var icon = _window.Icon ?? DesktopIcon.Create();
        _window.Icon = icon;
        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "Rokat",
            Menu = menu,
            IsVisible = true
        };
        TrayIcon.SetIcons(Application.Current!, [_trayIcon]);
        _trayIcon.Clicked += (_, _) => ShowWindow();
        _window.Closing += OnWindowClosing;
    }

    private static RenderTargetBitmap CreateMenuIcon(LucideIconKind kind)
    {
        const int size = 16;
        var icon = new LucideIcon { Kind = kind, Size = size, Foreground = Brushes.Black };
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        // Native menu items accept bitmaps, so rasterize the library icon with its own renderer.
        using var context = bitmap.CreateDrawingContext();
        icon.Render(context);
        return bitmap;
    }

    private void RefreshLabels()
    {
        _openItem?.Header = Strings.Get("UiOpenRokat");
        _exitItem?.Header = Strings.Get("TrayExit");
        _voiceItem?.Header = _currentVoice ?? Strings.Get("VoiceState_Idle");
    }

    public void SetCurrentVoice(string? voice)
    {
        _currentVoice = voice;
        _trayIcon?.ToolTipText = voice is null ? "Rokat" : $"Rokat — {voice}";
        RefreshLabels();
    }

    private void OnCultureChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
        return;

        void Refresh()
        {
            if (!_disposed) RefreshLabels();
        }
    }

    private void ShowWindow()
    {
        if (_disposed) return;
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Show();
        _window.Activate();
    }

    public void Exit() => RequestExit(defer: false);

    /// <summary>The updater has already confirmed application exit before starting the installer.</summary>
    internal void ExitAfterConfirmation() => RequestExit(defer: false, confirmed: true);

    private void RequestExit(bool defer, bool confirmed = false)
    {
        if (_disposed || _exitRequested) return;
        _exitRequested = true;
        if (defer) Dispatcher.UIThread.Post(() => BeginExit(confirmed));
        else BeginExit(confirmed);
    }

    private void BeginExit(bool confirmed)
    {
        if (!_disposed) UiEvent.Observe(ExitAsync(confirmed));
    }

    private async Task ExitAsync(bool confirmed)
    {
        if (!confirmed && _confirmExit is not null)
        {
            var accepted = false;
            try { accepted = await _confirmExit().ConfigureAwait(true); }
            finally
            {
                if (!accepted) _exitRequested = false;
            }
            if (!accepted || _disposed) return;
        }

        try
        {
            if (_exitAction is not null) await _exitAction().ConfigureAwait(true);
        }
        catch
        {
            // Shutdown must remain reliable even when a cleanup callback fails.
        }
        finally
        {
            if (!_disposed)
            {
                _allowWindowClose = true;
                _shutdown();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _messenger.Unregister<ShowDesktopWindowRequest>(this);
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        _allowWindowClose = true;
        _window.Closing -= OnWindowClosing;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _openItem?.Icon?.Dispose();
        _exitItem?.Icon?.Dispose();
        _voiceItem?.Icon?.Dispose();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_allowWindowClose || args.CloseReason is
                WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;

        // Keep the dispatcher alive until the normal exit cleanup completes.
        args.Cancel = true;
        if (_exitRequested) return;
        if (_closeApplicationOnWindowClose?.Invoke() == true)
        {
            // Leave the closing event before ExitAsync can shut down the lifetime.
            RequestExit(defer: true);
            return;
        }

        _window.Hide();
    }
}
