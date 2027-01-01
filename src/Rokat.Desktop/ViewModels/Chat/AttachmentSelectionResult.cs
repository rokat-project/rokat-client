using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Describes the result of selecting files for a message.</summary>
public sealed record AttachmentSelectionResult(int Added, IReadOnlyList<TextValue> Rejections, string? AddedFileName = null)
{
    public TextValue Summary => Added == 1 && Rejections.Count == 0
        ? TextValue.Resource("ChatAttachmentFileAdded")
        : TextValue.Resource("ChatAttachmentSelectionSummary", Added, Added + Rejections.Count);
}
