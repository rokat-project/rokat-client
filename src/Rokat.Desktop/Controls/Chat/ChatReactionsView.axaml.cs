using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Displays clickable reaction counts for a channel message or a direct message.</summary>
public sealed partial class ChatReactionsView : UserControl
{
    public static readonly StyledProperty<IEnumerable<ChatReactionItem>?> ReactionsProperty =
        AvaloniaProperty.Register<ChatReactionsView, IEnumerable<ChatReactionItem>?>(nameof(Reactions));

    public static readonly StyledProperty<ServerEmojiCatalogViewModel?> CatalogProperty =
        AvaloniaProperty.Register<ChatReactionsView, ServerEmojiCatalogViewModel?>(nameof(Catalog));

    public IEnumerable<ChatReactionItem>? Reactions
    {
        get => GetValue(ReactionsProperty);
        set => SetValue(ReactionsProperty, value);
    }

    public ServerEmojiCatalogViewModel? Catalog
    {
        get => GetValue(CatalogProperty);
        set => SetValue(CatalogProperty, value);
    }

    public ChatReactionsView() => InitializeComponent();
}
