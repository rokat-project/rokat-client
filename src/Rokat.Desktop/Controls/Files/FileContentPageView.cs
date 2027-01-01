using Avalonia.Controls;
using Avalonia.Media;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Decodes a bounded text page while realized and keeps its virtualized row height stable.</summary>
public sealed class FileContentPageView : UserControl
{
    private readonly TextBlock _text = new()
    {
        FontFamily = new FontFamily("Cascadia Mono,Consolas,monospace"),
        TextWrapping = TextWrapping.NoWrap,
        Focusable = false
    };

    private CancellationTokenSource? _request;
    private bool _attached;

    public FileContentPageView()
    {
        _text.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable("RokatChatFontSize"));
        _text.Bind(TextBlock.LineHeightProperty, this.GetResourceObservable("RokatChatLineHeight"));
        _text.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.FontSizeProperty || args.Property == TextBlock.LineHeightProperty)
                UpdatePageHeight();
        };
        Content = _text;
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            Load();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            Release();
        };
        DataContextChanged += (_, _) =>
        {
            Release();
            if (_attached) Load();
        };
    }

    private void Load()
    {
        if (DataContext is not FileContentPage page) return;
        Release();
        UpdatePageHeight(page);
        var request = _request = new CancellationTokenSource();
        _ = ReadAsync(page, request);
    }

    private async Task ReadAsync(FileContentPage page, CancellationTokenSource request)
    {
        try
        {
            var value = await page.ReadAsync(request.Token);
            if (ReferenceEquals(_request, request)) _text.Text = RemoveOneTrailingLineBreak(value);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (ReferenceEquals(_request, request))
                _text.Text = Localization.Strings.Get("UiPreviewUnavailable");
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;

            request.Dispose();
        }
    }

    private void Release()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        _text.Text = null;
    }

    private void UpdatePageHeight(FileContentPage? page = null)
    {
        page ??= DataContext as FileContentPage;
        if (page is null) return;

        var lineHeight = double.IsFinite(_text.LineHeight) && _text.LineHeight > 0
            ? _text.LineHeight
            : _text.FontSize * 20 / 14;
        Height = Math.Max(lineHeight, page.Lines * lineHeight);
    }

    private static string RemoveOneTrailingLineBreak(string value)
    {
        if (value.EndsWith("\r\n", StringComparison.Ordinal)) return value[..^2];
        if (value.EndsWith('\r') || value.EndsWith('\n') || value.EndsWith('\v') || value.EndsWith('\f') ||
            value.EndsWith('\u0085') ||
            value.EndsWith('\u2028') || value.EndsWith('\u2029'))
            return value[..^1];
        return value;
    }
}
