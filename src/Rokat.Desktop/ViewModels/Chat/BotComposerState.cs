using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

internal enum BotComposerMode { Message, Command }

/// <summary>Owns the drafts and transition guard for switching between messages and commands.</summary>
internal sealed class BotComposerState
{
    private sealed record Drafts(string Message, bool AutomaticSlash = false);
    private readonly Dictionary<(TextContextKey, Guid), Drafts> _drafts = [];
    public bool IsApplying { get; private set; }

    public string Open(TextContextKey context, Guid channel, string message)
    {
        var key = (context, channel);
        _drafts[key] = new Drafts(message, true);
        return "/";
    }

    public void ObserveDraft(TextContextKey context, Guid channel, string current)
    {
        var key = (context, channel);
        if (_drafts.TryGetValue(key, out var draft) && draft.AutomaticSlash && current != "/")
            _drafts[key] = draft with { AutomaticSlash = false };
    }

    public bool CanDiscardAutomaticSlash(TextContextKey context, Guid channel, string current) =>
        current == "/" && _drafts.GetValueOrDefault((context, channel))?.AutomaticSlash == true;

    public string Close(TextContextKey context, Guid channel)
    {
        var key = (context, channel);
        return _drafts.Remove(key, out var previous) ? previous.Message : string.Empty;
    }

    public bool TryClose(TextContextKey context, Guid channel, out string message)
    {
        if (_drafts.Remove((context, channel), out var previous))
        {
            message = previous.Message;
            return true;
        }
        message = string.Empty;
        return false;
    }

    // Closing the suggestions panel does not turn a command into a public chat message.
    public static BotComposerMode ModeFor(string text, bool commandsAvailable) =>
        commandsAvailable && text.AsSpan().TrimStart().StartsWith("/") ? BotComposerMode.Command : BotComposerMode.Message;

    public void Apply(Action change)
    {
        var previous = IsApplying;
        IsApplying = true;
        try { change(); }
        finally { IsApplying = previous; }
    }
}
