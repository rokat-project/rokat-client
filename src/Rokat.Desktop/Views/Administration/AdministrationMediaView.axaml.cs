using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Renders server media limits and the automatic AFK room draft.</summary>
public sealed partial class AdministrationMediaView : UserControl
{
    private AdministrationViewModel? _model;

    public AdministrationMediaView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AdministrationViewModel>(ObserveModel);
    }

    private void ObserveModel(AdministrationViewModel? model)
    {
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        _model = model;
        if (model is not null) model.PropertyChanged += OnModelChanged;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        var field = args.PropertyName switch
        {
            nameof(AdministrationViewModel.AfkName) => AfkNameField,
            nameof(AdministrationViewModel.AfkMinutes) => AfkMinutesField,
            _ => null
        };
        if (field is null || !field.IsKeyboardFocusWithin) return;

        // The section actions can appear as the value changes and reduce the scroll viewport.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(sender, _model) && field.IsKeyboardFocusWithin && field.IsEffectivelyVisible)
                field.BringIntoView(new Rect(0, 0, field.Bounds.Width, field.Bounds.Height + 8));
        }, DispatcherPriority.Loaded);
    }
}
