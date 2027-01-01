using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Views.Files;

/// <summary>Shows the complete private file or archive tree using disk-backed virtualized pages and explicit copy.</summary>
public sealed partial class FileContentViewer : UserControl
{
    private readonly CancellationTokenSource _lifetime = new();
    private FileContentDocument? _document;
    private IDisposable? _backgroundScope;
    private bool _closed;
    public event EventHandler? Closed;

    public FileContentViewer()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ClientCache.Shared.Clearing += OnCacheClearing;
        DetachedFromVisualTree += (_, _) =>
        {
            ClientCache.Shared.Clearing -= OnCacheClearing;
            Close();
        };
    }

    private void OnCacheClearing()
    {
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public void Open(string name, bool canCopy, Func<Stream, CancellationToken, Task> read) =>
        UiEvent.Observe(OpenAsync(name, canCopy, read));

    private async Task OpenAsync(string name, bool canCopy, Func<Stream, CancellationToken, Task> read)
    {
        if (_closed) return;
        _backgroundScope ??= ModalBackground.CoverWindow(this);
        NameText.Text = name;
        ToolTip.SetTip(NameText, name);
        CopyButton.IsVisible = canCopy;
        CopyButton.IsEnabled = false;
        LoadingState.SetKind(Pages, LoadingSkeletonKind.Text);
        LoadingState.SetIsLoading(Pages, true);
        StatusText.IsVisible = false;
        ErrorNotice.IsActive = false;
        var token = _lifetime.Token;
        try
        {
            var document = await FileContentDocument.LoadAsync(read, token);
            if (_closed)
            {
                document.Dispose();
                return;
            }

            _document = document;
            Pages.ItemsSource = document.Pages;
            if (document.Pages.Count == 0)
                ShowStatus(FileContentKinds.IsArchive(name) ? "FileContentEmptyArchive" : "UiFileEmpty");
            CopyButton.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_closed) ShowStatus("UiPreviewUnavailable", true);
        }
        finally
        {
            LoadingState.SetIsLoading(Pages, false);
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        LoadingState.SetIsLoading(Pages, false);
        _lifetime.Cancel();
        _backgroundScope?.Dispose();
        _backgroundScope = null;
        Pages.ItemsSource = null;
        _document?.Dispose();
        _document = null;
        _lifetime.Dispose();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs args)
    {
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void OnCopyClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(CopyContentAsync());

    private async Task CopyContentAsync()
    {
        if (_document is not { } document || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        CopyButton.IsEnabled = false;
        ErrorNotice.IsActive = false;
        try
        {
            var text = await document.ReadAllAsync(_lifetime.Token);
            if (_closed) return;

            await clipboard.SetTextAsync(text);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_closed)
            {
                ErrorNotice.EventKey = new object();
                ErrorNotice.IsActive = true;
            }
        }
        finally
        {
            if (!_closed) CopyButton.IsEnabled = true;
        }
    }

    private void ShowStatus(string key, bool error = false)
    {
        StatusText.Classes.Set("errorMessage", error);
        StatusText.Text = Strings.Get(key);
        StatusText.IsVisible = true;
    }
}
