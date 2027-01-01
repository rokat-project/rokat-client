using Avalonia;
using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Services.Images;

/// <summary>Scopes optional attachment layout state in ClientCache, including expanded text geometry across recycled rows.</summary>
public sealed class AttachmentPreviewLayouts
{
    private readonly string _scope = Guid.NewGuid().ToString("N");
    private readonly CancellationToken _lifetime;

    public AttachmentPreviewLayouts() { }

    internal AttachmentPreviewLayouts(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        // The chat lifetime clears geometry even after its views have detached.
        _lifetime.UnsafeRegister(static state => ((AttachmentPreviewLayouts)state!).Clear(), this);
    }

    public Size? Get(FileAttachmentDto? attachment)
    {
        return attachment switch
        {
            null => null,
            { PreviewWidth: > 0, PreviewHeight: > 0 } =>
                new Size(attachment.PreviewWidth.Value, attachment.PreviewHeight.Value),
            _ => _lifetime.IsCancellationRequested || ClientCache.Shared.IsClearing
                ? null
                : ClientCache.Shared.FindLayout(_scope, attachment)
        };
    }

    public void Remember(FileAttachmentDto attachment, Size size)
    {
        ClientCache.Shared.RememberLayout(_scope, attachment, size, _lifetime);
    }

    internal ContentPreviewLayout? GetContent(FileAttachmentDto? attachment)
    {
        return attachment is null || _lifetime.IsCancellationRequested || ClientCache.Shared.IsClearing
            ? null
            : ClientCache.Shared.FindContentLayout(_scope, attachment);
    }

    internal void RememberContent(FileAttachmentDto attachment, ContentPreviewLayout layout)
    {
        ClientCache.Shared.RememberContentLayout(_scope, attachment, layout, _lifetime);
    }

    public void Clear()
    {
        ClientCache.Shared.ClearLayouts(_scope);
    }
}

internal sealed record ContentPreviewLayout(
    bool Expanded,
    double NaturalWidth,
    double Height,
    double TextWidth,
    double FontSize,
    double LineHeight);
