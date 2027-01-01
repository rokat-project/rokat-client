using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Shows formatting commands persistently or while the editor has focus, using shared Rokat motion.</summary>
public sealed class MarkdownFormattingBar : WrapPanel
{
    public static readonly StyledProperty<TextBox?> EditorProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, TextBox?>(nameof(Editor));

    public static readonly StyledProperty<bool> IsPreviewProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, bool>(nameof(IsPreview),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsFormattingAllowedProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, bool>(nameof(IsFormattingAllowed), true);

    public static readonly StyledProperty<bool> IsAlwaysVisibleProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, bool>(nameof(IsAlwaysVisible));

    public static readonly StyledProperty<bool> IsTransientOverlayProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, bool>(nameof(IsTransientOverlay));
    public static readonly StyledProperty<Popup?> RelatedPopupProperty =
        AvaloniaProperty.Register<MarkdownFormattingBar, Popup?>(nameof(RelatedPopup));

    public bool IsTransientOverlay
    {
        get => GetValue(IsTransientOverlayProperty);
        set => SetValue(IsTransientOverlayProperty, value);
    }

    public Popup? RelatedPopup
    {
        get => GetValue(RelatedPopupProperty);
        set => SetValue(RelatedPopupProperty, value);
    }

    public bool IsAlwaysVisible
    {
        get => GetValue(IsAlwaysVisibleProperty);
        set => SetValue(IsAlwaysVisibleProperty, value);
    }

    public bool IsFormattingAllowed
    {
        get => GetValue(IsFormattingAllowedProperty);
        set => SetValue(IsFormattingAllowedProperty, value);
    }

    private readonly MenuFlyout _moreFlyout;
    private readonly List<(AvaloniaObject Target, AvaloniaProperty Property, TextValue Label, ShortcutAction Action)>
        _shortcutCaptions = [];
    private TextBox? _observedEditor;
    private Control? _focusScope;
    private Control? _editorScope;
    private TopLevel? _inputRoot;
    private bool _overlayDismissed;
    private bool _overlayEngaged;
    private bool _attached;
    private bool _focusRefreshQueued;
    private long _focusRevision;

    public TextBox? Editor
    {
        get => GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    public bool IsPreview
    {
        get => GetValue(IsPreviewProperty);
        set => SetValue(IsPreviewProperty, value);
    }

    public MarkdownFormattingBar()
    {
        IsVisible = false;
        UiMotion.SetEffect(this, MotionEffect.Up);
        UiMotion.SetIsShown(this, false);
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        AddButton("Bold", MarkdownEditorAction.Bold);
        AddButton("Italic", MarkdownEditorAction.Italic);
        AddButton("Strikethrough", MarkdownEditorAction.Strikethrough);
        AddButton(nameof(LucideIconKind.FileCode), MarkdownEditorAction.CodeBlock);
        AddButton("Link", MarkdownEditorAction.Link);
        AddButton("Quote", MarkdownEditorAction.Quote);
        AddButton(nameof(LucideIconKind.List), MarkdownEditorAction.BulletList);
        AddButton(nameof(LucideIconKind.ListOrdered), MarkdownEditorAction.OrderedList);

        var more = Button("Ellipsis", TextValue.Resource("MarkdownMore"));
        _moreFlyout = new FormattingMenuFlyout(this);
        _moreFlyout.Opened += (_, _) => QueueFocusRefresh();
        _moreFlyout.Closed += (_, _) => QueueFocusRefresh();
        more.Flyout = _moreFlyout;
        Children.Add(more);

        var preview = new ToggleButton
        {
            Content = Icon("Eye"),
            MinWidth = 36,
            MinHeight = 36,
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 2, 2)
        };
        preview.Classes.Add("quiet");
        preview.Classes.Add("iconButton");
        Localize(preview, ToolTip.TipProperty, TextValue.Resource("MarkdownPreview"), ShortcutAction.ToggleMarkdownPreview);
        preview.Bind(ToggleButton.IsCheckedProperty,
            CompiledBinding.Create((MarkdownFormattingBar control) => control.IsPreview,
                source: this, mode: BindingMode.TwoWay));
        preview.Click += (_, _) => Editor?.Focus();
        Children.Add(preview);
    }

    public void TogglePreview()
    {
        if (IsTransientOverlay && Editor?.IsKeyboardFocusWithin == true) ResumeOverlay();
        SetCurrentValue(IsPreviewProperty, HasFormattingFocus && !IsPreview);
        Editor?.Focus();
    }

    private bool HasFormattingFocus => _attached && IsFormattingAllowed &&
        (!IsTransientOverlay || !_overlayDismissed) &&
        (Editor?.IsKeyboardFocusWithin == true || IsKeyboardFocusWithin ||
         _focusScope?.IsKeyboardFocusWithin == true || _moreFlyout.IsOpen ||
         !IsTransientOverlay && _editorScope?.IsKeyboardFocusWithin == true ||
         IsTransientOverlay && _overlayEngaged && (RelatedPopup?.IsOpen == true ||
             Editor?.ContextMenu?.IsOpen == true || Editor?.ContextFlyout?.IsOpen == true));

    /// <summary>Dismisses the ordinary composer overlay without changing selection or text focus.</summary>
    public void DismissOverlay()
    {
        if (!IsTransientOverlay) return;
        _overlayDismissed = true;
        _overlayEngaged = false;
        SetCurrentValue(IsPreviewProperty, false);
        _moreFlyout.Hide();
        UiMotion.SetIsShown(this, false);
    }

    private void ResumeOverlay()
    {
        if (!IsTransientOverlay) return;
        _overlayDismissed = false;
        _overlayEngaged = true;
        QueueFocusRefresh();
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (Within(args.Source, Editor))
        {
            ResumeOverlay();
            return;
        }

        if (!_overlayEngaged && Editor?.IsKeyboardFocusWithin != true && UiMotion.GetIsShown(this) != true) return;
        if (Within(args.Source, _focusScope) || Within(args.Source, this) || IsOwnedPopup(args.Source)) return;
        // Unlike focus loss, pressing an inert message/timeline background leaves the TextBox focused.
        // Dismiss before the target handles the input so subsequent programmatic focus cannot reopen it.
        DismissOverlay();
    }

    private void OnRootKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || _overlayDismissed || !IsVisible || _moreFlyout.IsOpen ||
            RelatedPopup?.IsOpen == true || Editor?.ContextMenu?.IsOpen == true ||
            Editor?.ContextFlyout?.IsOpen == true ||
            !(Within(args.Source, Editor) || Within(args.Source, _focusScope)) ||
            !ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        DismissOverlay();
        // Editor Escape must still cancel an existing reply or perform other established actions.
        // Only consume Escape when it belongs to a toolbar/preview control, never an editor.
        if (!Within(args.Source, Editor)) args.Handled = true;
    }

    private void OnRootDeactivated(object? sender, EventArgs args)
    {
        if (_moreFlyout.IsOpen || RelatedPopup?.IsOpen == true || Editor?.ContextMenu?.IsOpen == true ||
            Editor?.ContextFlyout?.IsOpen == true) return;
        DismissOverlay();
    }

    private bool IsOwnedPopup(object? source) =>
        Within(source, RelatedPopup?.Child) ||
        Within(source, _moreFlyout.Popup?.Child) ||
        _moreFlyout.Items.OfType<Control>().Any(item => Within(source, item)) ||
        Within(source, Editor?.ContextMenu) ||
        Within(source, (Editor?.ContextFlyout as PopupFlyoutBase)?.Popup?.Child);

    private static bool Within(object? source, Control? scope) =>
        scope is not null && (ReferenceEquals(source, scope) ||
            source is Visual visual && visual.GetVisualAncestors().Contains(scope) ||
            source is ILogical logical && logical.GetLogicalAncestors().Contains(scope));

    private void OnEditorGotFocus(object? sender, FocusChangedEventArgs args)
    {
        // Focus() on popup closure (including NavigationMethod.Pointer) is not a pointer event.
        if (args.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional) ResumeOverlay();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (_overlayDismissed && !args.Handled && args.Key is not (Key.Escape or Key.Tab or Key.LeftCtrl or
                Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
            ResumeOverlay();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        WeakReferenceMessenger.Default.Register<MarkdownFormattingBar, ShortcutBindingsChanged>(this,
            static (bar, _) => bar.RefreshShortcutCaptions());
        ObserveEditor(Editor);
        // The preview shares the toolbar scope. The ordinary composer has a separate
        // editor scope, including its attachment and emoji controls.
        _focusScope = Parent as Control;
        if (_focusScope is not null) _focusScope.PropertyChanged += OnEditorPropertyChanged;
        if (IsTransientOverlay && TopLevel.GetTopLevel(this) is { } root)
        {
            _inputRoot = root;
            root.AddHandler(PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            root.AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
            if (root is WindowBase window) window.Deactivated += OnRootDeactivated;
        }
        QueueFocusRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _focusRevision++;
        _focusRefreshQueued = false;
        if (_inputRoot is { } root)
        {
            root.RemoveHandler(PointerPressedEvent, OnRootPointerPressed);
            root.RemoveHandler(KeyDownEvent, OnRootKeyDown);
            if (root is WindowBase window) window.Deactivated -= OnRootDeactivated;
            _inputRoot = null;
        }
        _overlayDismissed = false;
        _overlayEngaged = false;
        ObserveEditor(null);
        if (_focusScope is not null) _focusScope.PropertyChanged -= OnEditorPropertyChanged;
        _focusScope = null;
        _moreFlyout.Hide();
        SetCurrentValue(IsPreviewProperty, false);
        UiMotion.SetIsShown(this, false);
        WeakReferenceMessenger.Default.UnregisterAll(this);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EditorProperty && _attached)
        {
            ObserveEditor(Editor);
            QueueFocusRefresh();
        }
        else if (change.Property == IsKeyboardFocusWithinProperty || change.Property == IsFormattingAllowedProperty ||
                 change.Property == IsAlwaysVisibleProperty)
        {
            if (!IsFormattingAllowed) _moreFlyout.Hide();
            QueueFocusRefresh();
        }
    }

    private void ObserveEditor(TextBox? editor)
    {
        if (ReferenceEquals(editor, _observedEditor)) return;
        if (_observedEditor is not null)
        {
            _observedEditor.PropertyChanged -= OnEditorPropertyChanged;
            _observedEditor.GotFocus -= OnEditorGotFocus;
            _observedEditor.RemoveHandler(KeyDownEvent, OnEditorKeyDown);
        }
        if (_editorScope is not null) _editorScope.PropertyChanged -= OnEditorPropertyChanged;
        _observedEditor = editor;
        _editorScope = editor?.Parent as Control;
        if (editor is not null)
        {
            editor.PropertyChanged += OnEditorPropertyChanged;
            if (IsTransientOverlay)
            {
                editor.GotFocus += OnEditorGotFocus;
                editor.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
            }
        }
        if (_editorScope is not null) _editorScope.PropertyChanged += OnEditorPropertyChanged;
    }

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsKeyboardFocusWithinProperty) QueueFocusRefresh();
    }

    private void QueueFocusRefresh()
    {
        if (!_attached || _focusRefreshQueued) return;
        _focusRefreshQueued = true;
        var revision = _focusRevision;
        // Focus leaves the TextBox before arriving at a toolbar button or popup.
        // Settle the complete input event before deciding whether to close.
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _focusRevision) return;
            _focusRefreshQueued = false;
            if (!_attached) return;
            if (IsTransientOverlay && !_overlayDismissed && Editor?.IsKeyboardFocusWithin == true)
                _overlayEngaged = true;
            var shown = _attached && IsFormattingAllowed && (IsAlwaysVisible || HasFormattingFocus);
            if (!shown)
            {
                _overlayEngaged = false;
                SetCurrentValue(IsPreviewProperty, false);
            }
            UiMotion.SetIsShown(this, shown);
        }, DispatcherPriority.Input);
    }

    private void PopulateMenu(MenuFlyout menu)
    {
        if (menu.Items.Count != 0) return;
        menu.Items.Add(Item(MarkdownEditorAction.Heading1, LucideIconKind.Heading1));
        menu.Items.Add(Item(MarkdownEditorAction.Heading2, LucideIconKind.Heading2));
        menu.Items.Add(Item(MarkdownEditorAction.Table, LucideIconKind.Table));
        menu.Items.Add(Item(MarkdownEditorAction.TaskList, LucideIconKind.ListTodo));
        menu.Items.Add(Item(MarkdownEditorAction.Details, LucideIconKind.ChevronDown));
        menu.Items.Add(new Separator());
        var alerts = new MenuItem { Icon = new LucideIcon { Kind = LucideIconKind.MessageSquare, Size = 16 } };
        Localize(alerts, HeaderedSelectingItemsControl.HeaderProperty, TextValue.Resource("MarkdownAlerts"));
        alerts.Items.Add(Item(MarkdownEditorAction.AlertCustom, LucideIconKind.Pencil));
        alerts.Items.Add(new Separator());
        alerts.Items.Add(Item(MarkdownEditorAction.AlertNote, LucideIconKind.Info));
        alerts.Items.Add(Item(MarkdownEditorAction.AlertTip, LucideIconKind.Lightbulb));
        alerts.Items.Add(Item(MarkdownEditorAction.AlertImportant, LucideIconKind.CircleExclamationPoint));
        alerts.Items.Add(Item(MarkdownEditorAction.AlertWarning, LucideIconKind.TriangleExclamationPoint));
        alerts.Items.Add(Item(MarkdownEditorAction.AlertCaution, LucideIconKind.OctagonExclamationPoint));
        menu.Items.Add(alerts);
    }

    private void AddButton(string icon, MarkdownEditorAction action)
    {
        var (label, shortcut) = MarkdownEditorActions.GetCommandLabel(action);
        var button = Button(icon, label, shortcut);
        button.Click += (_, _) => Apply(action);
        Children.Add(button);
    }

    private Button Button(string icon, TextValue label, ShortcutAction? action = null)
    {
        var button = new Button
        {
            Content = Icon(icon),
            MinWidth = 36,
            MinHeight = 36,
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 2, 2)
        };
        button.Classes.Add("quiet");
        button.Classes.Add("iconButton");
        Localize(button, ToolTip.TipProperty, label, action);
        return button;
    }

    private MenuItem Item(MarkdownEditorAction action, LucideIconKind icon)
    {
        var item = new MenuItem { Icon = new LucideIcon { Kind = icon, Size = 16 } };
        var (label, shortcut) = MarkdownEditorActions.GetCommandLabel(action);
        Localize(item, HeaderedSelectingItemsControl.HeaderProperty, label, shortcut);
        item.Click += (_, args) =>
        {
            Apply(action);
            args.Handled = true;
        };
        return item;
    }

    private void Apply(MarkdownEditorAction action)
    {
        if (IsFormattingAllowed && Editor is { } editor) MarkdownEditorActions.Apply(editor, action);
    }

    private static LucideIcon Icon(string name)
    {
        return new LucideIcon
        {
            Kind = Enum.TryParse<LucideIconKind>(name, out var kind) ? kind : default,
            Size = 18
        };
    }

    private void Localize(AvaloniaObject target, AvaloniaProperty property, TextValue label,
        ShortcutAction? action = null)
    {
        target.Bind(property, CompiledBinding.Create((LocalizationService service) => service.Culture,
            source: LocalizationService.Current, converter: new CaptionConverter(label, action)));
        if (action is { } shortcutAction)
            _shortcutCaptions.Add((target, property, label, shortcutAction));
    }

    private void RefreshShortcutCaptions()
    {
        var culture = LocalizationService.Current.Culture;
        foreach (var caption in _shortcutCaptions)
        {
            var value = new CaptionConverter(caption.Label, caption.Action)
                .Convert(culture, typeof(string), null, CultureInfo.CurrentCulture);
            caption.Target.SetCurrentValue(caption.Property, value);
        }
    }

    /// <summary>Creates formatting commands on first opening before Avalonia captures the menu's backing collection.</summary>
    private sealed class FormattingMenuFlyout(MarkdownFormattingBar owner) : MenuFlyout
    {
        protected override Control CreatePresenter()
        {
            // Opening runs after CreatePresenter, when an empty ItemCollection has already been unwrapped.
            owner.PopulateMenu(this);
            return base.CreatePresenter();
        }
    }

    /// <summary>Refreshes command captions and tooltips when the application language changes.</summary>
    private sealed class CaptionConverter(TextValue label, ShortcutAction? action) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var caption = LocalizationService.Current.Render(label);
            return action is null ? caption : caption + " (" + ShortcutBindings.GetDisplay(action.Value) + ")";
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return AvaloniaProperty.UnsetValue;
        }
    }
}
