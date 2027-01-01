using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Confirms the version to apply before a title bar action closes the running client.</summary>
public sealed partial class UpdateRestartWindow : Window
{
    public TextValue Question { get; } = TextValue.Raw("");
    public TextValue Explanation { get; } = TextValue.Resource("UpdatesRestartExplanation");
    public TextValue CancelLabel { get; } = TextValue.Resource("UiLater");
    public TextValue ConfirmLabel { get; } = TextValue.Resource("UpdatesRestart");

    public UpdateRestartWindow() => InitializeComponent();

    internal UpdateRestartWindow(string version, bool restore = false) : this()
    {
        Question = TextValue.Resource(restore ? "UpdatesRestoreQuestion" : "UpdatesRestartQuestion", version);
        if (restore)
        {
            Explanation = TextValue.Resource("UpdatesRestoreExplanation");
            CancelLabel = TextValue.Resource("Cancel");
            ConfirmLabel = TextValue.Resource("UpdatesRestoreAction", version);
        }
        DataContext = this;
        Opened += (_, _) => Later.Focus();
    }

    private void OnLater(object? sender, RoutedEventArgs args) => Close(false);
    private void OnRestart(object? sender, RoutedEventArgs args) => Close(true);
}
