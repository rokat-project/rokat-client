using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Administration;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Hosts the context editor for a single server channel.</summary>
public sealed partial class AdminChannelView : UserControl
{
    private AdminChannelViewModel? _model;

    public AdminChannelView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AdminChannelViewModel>(Observe);
    }

    private void Observe(AdminChannelViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        if (_model is not null) _model.PropertyChanged -= OnEditorChanged;
        _model = model;
        if (model is null) return;
        model.PropertyChanged += OnEditorChanged;
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model is not { } model) return;
        switch (e.PropertyName)
        {
            case nameof(AdminChannelViewModel.IsDeleteConfirmationVisible):
            case nameof(AdminChannelViewModel.IsArchiveConfirmationVisible):
                var deleting = e.PropertyName == nameof(AdminChannelViewModel.IsDeleteConfirmationVisible);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_model, model) || !IsEffectivelyVisible) return;
                    var button = deleting
                        ? model.IsDeleteConfirmationVisible ? CancelDeleteButton : DeleteButton
                        : model.IsArchiveConfirmationVisible ? CancelArchiveButton : ArchiveButton;
                    if (!button.IsEffectivelyVisible) return;
                    button.Focus();
                    if (ActionSection.Bounds.Height <= EditorScroll.Viewport.Height) ActionSection.BringIntoView();
                    else button.BringIntoView();
                }, DispatcherPriority.Loaded);
                return;
            case nameof(AdminChannelViewModel.IsAccessExpanded) when model.IsAccessExpanded:
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_model, model) || !model.IsAccessExpanded || !AccessSection.IsEffectivelyVisible)
                        return;
                    var height = Math.Min(AccessSection.Bounds.Height, EditorScroll.Viewport.Height);
                    AccessSection.BringIntoView(new Rect(0, 0, AccessSection.Bounds.Width, height));
                }, DispatcherPriority.Loaded);
                return;
            case nameof(AdminChannelViewModel.IsIconPickerOpen):
                if (!model.IsIconPickerOpen && IconPickerToggle.Flyout is { IsOpen: true } flyout)
                    flyout.Hide();
                return;
            case nameof(AdminChannelViewModel.FilteredIcons):
                Dispatcher.UIThread.Post(SelectCurrentIcon, DispatcherPriority.Loaded);
                return;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled && _model is { IsActionConfirmationVisible: true } model)
        {
            e.Handled = true;
            if (model.IsBusy) return;
            if (model.IsDeleteConfirmationVisible) model.CancelDeleteCommand.Execute(null);
            else model.CancelArchiveCommand.Execute(null);
            return;
        }
        base.OnKeyDown(e);
    }

    private void IconPickerOpened(object? sender, EventArgs e)
    {
        var model = _model;
        if (model is null) return;
        model.IsIconPickerOpen = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_model, model) || !model.IsIconPickerOpen) return;
            SelectCurrentIcon();
            IconSearchInput.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void IconPickerClosed(object? sender, EventArgs e)
    {
        _model?.IsIconPickerOpen = false;
    }

    private void IconSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e)
        {
            case { Key: Key.Down } when _model is { FilteredIcons.Count: > 0 }:
                if (IconOptionsList.SelectedIndex < 0) IconOptionsList.SelectedIndex = 0;
                IconOptionsList.Focus();
                e.Handled = true;
                break;
            case { Key: Key.Escape }:
                CloseIconPicker();
                e.Handled = true;
                break;
        }
    }

    private void IconOptionsKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e)
        {
            case { Key: Key.Enter } when IconOptionsList.SelectedItem is ChannelIconChoice choice:
                _model?.SelectIconCommand.Execute(choice);
                e.Handled = true;
                break;
            case { Key: Key.Escape }:
                CloseIconPicker();
                e.Handled = true;
                break;
        }
    }

    private void IconOptionsTapped(object? sender, TappedEventArgs e)
    {
        if (_model is not { } model || e.Source is not Visual source ||
            source.GetSelfAndVisualAncestors().FirstOrDefault(control => control is ListBoxItem)
                is not ListBoxItem { DataContext: ChannelIconChoice choice }) return;
        model.SelectIconCommand.Execute(choice);
        e.Handled = true;
    }

    private void CloseIconPicker()
    {
        IconPickerToggle.Flyout?.Hide();
        IconPickerToggle.Focus();
    }

    private void SelectCurrentIcon()
    {
        if (_model is not { IsIconPickerOpen: true } model) return;
        IconOptionsList.SelectedItem = model.IconKey is { } key
            ? model.FilteredIcons.FirstOrDefault(choice => choice.Key == key)
            : null;
    }
}
