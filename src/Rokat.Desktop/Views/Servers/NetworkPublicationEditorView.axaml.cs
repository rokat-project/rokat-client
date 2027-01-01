using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Provides the shared public server card fields and category choices.</summary>
public sealed partial class NetworkPublicationEditorView : UserControl
{
    private string _languageBeforeEdit = string.Empty;
    private bool _editingLanguage;

    public NetworkPublicationEditorView()
    {
        InitializeComponent();
        DescriptionInput.AddHandler(KeyDownEvent, OnDescriptionKeyDown, RoutingStrategies.Tunnel);
        LanguagePicker.ItemFilter = (search, item) =>
            item is NetworkLanguageChoice language && language.Matches(search ?? string.Empty);
        LanguagePicker.AddHandler(GotFocusEvent, OnLanguageGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        LanguagePicker.AddHandler(LostFocusEvent, OnLanguageLostFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) => _editingLanguage = false;
        LanguagePicker.AddHandler(KeyDownEvent, OnLanguageKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnLanguageGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (!_editingLanguage && DataContext is NetworkPublicationEditorViewModel model)
        {
            _languageBeforeEdit = model.Language;
            _editingLanguage = true;
        }
    }

    private void OnLanguageLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (DataContext is not NetworkPublicationEditorViewModel model) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DataContext, model) || LanguagePicker.IsKeyboardFocusWithin) return;
            model.CommitLanguageInput();
            _editingLanguage = false;
        }, DispatcherPriority.Background);
    }

    private void OnLanguageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || DataContext is not NetworkPublicationEditorViewModel model) return;
        var cancel = e.Key == Key.Escape;
        var previous = _languageBeforeEdit;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DataContext, model)) return;
            if (cancel) model.RestoreLanguage(previous);
            else model.CommitLanguageInput();
            _languageBeforeEdit = model.Language;
        }, DispatcherPriority.Background);
    }

    private void OnDescriptionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var input = DescriptionInput;
        var start = Math.Min(input.SelectionStart, input.SelectionEnd);
        input.SelectedText = " ";
        input.CaretIndex = start + 1;
        e.Handled = true;
    }
}
