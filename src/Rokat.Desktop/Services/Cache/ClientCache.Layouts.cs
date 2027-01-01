using Avalonia;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Stores optional message geometry in the same memory budget without treating it as permission to read a file.</summary>
public sealed partial class ClientCache
{
    private static string LayoutKey(string scope, FileAttachmentDto file)
    {
        return $"layout:{scope}|{file.FileId:D}|{file.Size}";
    }

    internal Size? FindLayout(string scope, FileAttachmentDto file)
    {
        return Find<LayoutInfo>(LayoutKey(scope, file))?.Size;
    }

    internal void RememberLayout(string scope, FileAttachmentDto file, Size size, CancellationToken lifetime)
    {
        RememberLayout(scope, file, size, static (layout, value) => layout.Size = value, lifetime);
    }

    internal ContentPreviewLayout? FindContentLayout(string scope, FileAttachmentDto file)
    {
        return Find<LayoutInfo>(LayoutKey(scope, file))?.Content;
    }

    internal void RememberContentLayout(string scope, FileAttachmentDto file, ContentPreviewLayout content,
        CancellationToken lifetime)
    {
        RememberLayout(scope, file, content, static (layout, value) => layout.Content = value, lifetime);
    }

    private void RememberLayout<T>(string scope, FileAttachmentDto file, T value, Action<LayoutInfo, T> update,
        CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (_clearing || lifetime.IsCancellationRequested) return;
            var id = LayoutKey(scope, file);
            if (Find<LayoutInfo>(id) is { } saved)
            {
                update(saved, value);
                return;
            }

            // Geometry is optional: a synchronous layout pass never waits for UI resource eviction.
            const long cost = 512;
            if (_memoryBytes + cost > _memoryLimitBytes) return;
            _memoryBytes += cost;
            var budget = new Reservation(this, cost);
            var layout = new LayoutInfo();
            update(layout, value);
            Publish(id, layout, () => true, () =>
            {
                budget.Dispose();
                return Task.CompletedTask;
            }, _lifetime.Token);
        }
    }

    internal void ClearLayouts(string scope)
    {
        var prefix = $"layout:{scope}|";
        lock (_gate)
        {
            foreach (var id in _memory.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                         .ToArray())
                Remove(id);
        }
    }

    private sealed class LayoutInfo
    {
        public Size? Size { get; set; }
        public ContentPreviewLayout? Content { get; set; }
    }
}
