using Avalonia.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Input;

internal enum ShortcutAction
{
    ServerMenu,
    Dismiss,
    SendMessage,
    PasteToComposer,
    SaveOrSubmit,
    SearchConversation,
    DeleteConversation,
    AddForumTag,
    SearchForum,
    OpenFile,
    ConfirmFileName,
    PreviousImage,
    NextImage,
    ZoomInImage,
    ZoomOutImage,
    FitImage,
    ToggleMarkdownPreview,
    MarkdownBold,
    MarkdownItalic,
    MarkdownInlineCode,
    MarkdownLink,
    MarkdownStrikethrough,
    MarkdownCodeBlock,
    MarkdownQuote,
    MarkdownBulletList,
    MarkdownOrderedList,
    MarkdownTaskList,
    MarkdownHeading1,
    MarkdownHeading2,
    MarkdownHeading3,
    MarkdownHeading4,
    MarkdownHeading5,
    MarkdownHeading6,
    MarkdownIndent,
    MarkdownOutdent,
    ToggleMicrophone,
    ToggleSpeakers,
    AcceptIncomingCall,
    DeclineIncomingCall,
    ToggleGameOverlay
}

internal enum ShortcutGroup { General, Voice, Chat, Files, Markdown, GameOverlay }

internal enum ShortcutDefaultModifiers { Exact, Any, WithoutShift, IncludesControl }

internal sealed record ShortcutDefinition(
    ShortcutAction Action, ShortcutGroup Group, Key Key, KeyModifiers Modifiers, Key? AlternateKey = null,
    bool IsConfigurable = true)
{
    public TextValue Label => Action switch
    {
        ShortcutAction.MarkdownHeading1 => TextValue.Resource("ShortcutMarkdownHeading", 1),
        ShortcutAction.MarkdownHeading2 => TextValue.Resource("ShortcutMarkdownHeading", 2),
        ShortcutAction.MarkdownHeading3 => TextValue.Resource("ShortcutMarkdownHeading", 3),
        ShortcutAction.MarkdownHeading4 => TextValue.Resource("ShortcutMarkdownHeading", 4),
        ShortcutAction.MarkdownHeading5 => TextValue.Resource("ShortcutMarkdownHeading", 5),
        ShortcutAction.MarkdownHeading6 => TextValue.Resource("ShortcutMarkdownHeading", 6),
        ShortcutAction.AcceptIncomingCall => TextValue.Resource("DirectCallAccept"),
        ShortcutAction.DeclineIncomingCall => TextValue.Resource("DirectCallDecline"),
        _ => TextValue.Resource($"Shortcut{Action}")
    };
}

/// <summary>Defines the existing desktop commands and the keys used on profiles without overrides.</summary>
internal static class ShortcutCatalog
{
    private const KeyModifiers Control = KeyModifiers.Control;
    private const KeyModifiers Shift = KeyModifiers.Shift;
    private const KeyModifiers Alt = KeyModifiers.Alt;

    public static IReadOnlyDictionary<ShortcutAction, ShortcutDefinition> All { get; } = new ShortcutDefinition[]
    {
        new(ShortcutAction.ServerMenu, ShortcutGroup.General, Key.F10, Shift),
        new(ShortcutAction.Dismiss, ShortcutGroup.General, Key.Escape, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.ToggleMicrophone, ShortcutGroup.Voice, Key.M, Control | Shift),
        new(ShortcutAction.ToggleSpeakers, ShortcutGroup.Voice, Key.D, Control | Shift),
        new(ShortcutAction.AcceptIncomingCall, ShortcutGroup.Voice, Key.Enter, Control),
        new(ShortcutAction.DeclineIncomingCall, ShortcutGroup.Voice, Key.Escape, KeyModifiers.None),
        new(ShortcutAction.ToggleGameOverlay, ShortcutGroup.GameOverlay, Key.G, Control | Shift),
        new(ShortcutAction.SendMessage, ShortcutGroup.Chat, Key.Enter, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.PasteToComposer, ShortcutGroup.Chat, Key.V, Control, IsConfigurable: false),
        new(ShortcutAction.SaveOrSubmit, ShortcutGroup.Chat, Key.Enter, Control),
        new(ShortcutAction.SearchConversation, ShortcutGroup.Chat, Key.F, Control),
        new(ShortcutAction.DeleteConversation, ShortcutGroup.Chat, Key.Delete, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.AddForumTag, ShortcutGroup.Chat, Key.Enter, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.SearchForum, ShortcutGroup.Chat, Key.Enter, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.OpenFile, ShortcutGroup.Files, Key.Enter, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.ConfirmFileName, ShortcutGroup.Files, Key.Enter, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.PreviousImage, ShortcutGroup.Files, Key.Left, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.NextImage, ShortcutGroup.Files, Key.Right, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.ZoomInImage, ShortcutGroup.Files, Key.OemPlus, KeyModifiers.None, Key.Add,
            IsConfigurable: false),
        new(ShortcutAction.ZoomOutImage, ShortcutGroup.Files, Key.OemMinus, KeyModifiers.None, Key.Subtract,
            IsConfigurable: false),
        new(ShortcutAction.FitImage, ShortcutGroup.Files, Key.Home, KeyModifiers.None, IsConfigurable: false),
        new(ShortcutAction.ToggleMarkdownPreview, ShortcutGroup.Markdown, Key.P, Control | Shift),
        new(ShortcutAction.MarkdownBold, ShortcutGroup.Markdown, Key.B, Control),
        new(ShortcutAction.MarkdownItalic, ShortcutGroup.Markdown, Key.I, Control),
        new(ShortcutAction.MarkdownInlineCode, ShortcutGroup.Markdown, Key.E, Control),
        new(ShortcutAction.MarkdownLink, ShortcutGroup.Markdown, Key.K, Control),
        new(ShortcutAction.MarkdownStrikethrough, ShortcutGroup.Markdown, Key.X, Control | Shift),
        new(ShortcutAction.MarkdownCodeBlock, ShortcutGroup.Markdown, Key.C, Control | Shift),
        new(ShortcutAction.MarkdownQuote, ShortcutGroup.Markdown, Key.Q, Control | Shift),
        new(ShortcutAction.MarkdownBulletList, ShortcutGroup.Markdown, Key.L, Control | Shift),
        new(ShortcutAction.MarkdownOrderedList, ShortcutGroup.Markdown, Key.O, Control | Shift),
        new(ShortcutAction.MarkdownTaskList, ShortcutGroup.Markdown, Key.T, Control | Shift),
        new(ShortcutAction.MarkdownHeading1, ShortcutGroup.Markdown, Key.D1, Control | Alt),
        new(ShortcutAction.MarkdownHeading2, ShortcutGroup.Markdown, Key.D2, Control | Alt),
        new(ShortcutAction.MarkdownHeading3, ShortcutGroup.Markdown, Key.D3, Control | Alt),
        new(ShortcutAction.MarkdownHeading4, ShortcutGroup.Markdown, Key.D4, Control | Alt),
        new(ShortcutAction.MarkdownHeading5, ShortcutGroup.Markdown, Key.D5, Control | Alt),
        new(ShortcutAction.MarkdownHeading6, ShortcutGroup.Markdown, Key.D6, Control | Alt),
        new(ShortcutAction.MarkdownIndent, ShortcutGroup.Markdown, Key.Right, Control | Alt),
        new(ShortcutAction.MarkdownOutdent, ShortcutGroup.Markdown, Key.Left, Control | Alt)
    }.ToDictionary(definition => definition.Action);
}
