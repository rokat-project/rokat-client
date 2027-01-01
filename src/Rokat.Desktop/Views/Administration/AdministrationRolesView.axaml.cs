using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Renders role settings and permissions for the administration workspace.</summary>
public sealed partial class AdministrationRolesView : UserControl
{
    private const double SplitPaneMinimumWidth = 860;
    private const double RoleListWidth = 250;

    public static readonly StyledProperty<bool> IsWideLayoutProperty =
        AvaloniaProperty.Register<AdministrationRolesView, bool>(nameof(IsWideLayout));

    private IPointer? _roleDragPointer;
    private readonly VerticalReorderDrag<AdministrationRoleRow> _roleDrag = new();
    private ItemsControl? _roleList;
    private AdministrationViewModel? _model;
    private int _navigationRevision;
    private TabItem? _previousRoleTab;
    private (bool Editor, bool Members, Guid? RoleId) _navigation;

    public AdministrationRolesView()
    {
        InitializeComponent();
        SizeChanged += OnRolesSizeChanged;
        this.ObserveAttachedDataContext<AdministrationViewModel>(ObserveModel);
        AddHandler(PointerMovedEvent, OnRolePointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnRolePointerReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => ResetRoleDrag();
        DetachedFromVisualTree += (_, _) => ResetRoleDrag();
    }

    public bool IsWideLayout
    {
        get => GetValue(IsWideLayoutProperty);
        private set => SetValue(IsWideLayoutProperty, value);
    }

    private void OnRolesSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        var isWide = args.NewSize.Width >= SplitPaneMinimumWidth;
        if (IsWideLayout == isWide) return;
        IsWideLayout = isWide;
        RoleWorkspaceGrid.ColumnDefinitions[0].Width = isWide
            ? new GridLength(RoleListWidth)
            : new GridLength(1, GridUnitType.Star);
        RoleWorkspaceGrid.ColumnDefinitions[1].Width = isWide
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        Grid.SetColumn(RoleEditorPane, isWide ? 1 : 0);
        ScheduleRoleNavigation();
    }

    private void ObserveModel(AdministrationViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        if (_model is not null) _model.PropertyChanged -= OnRoleNavigationChanged;
        _navigationRevision++;
        _model = model;
        _navigation = default;
        if (model is not null) model.PropertyChanged += OnRoleNavigationChanged;
        ScheduleRoleNavigation();
    }

    private void OnRoleNavigationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AdministrationViewModel.ShowRoleList)
            or nameof(AdministrationViewModel.SelectedRole)
            or nameof(AdministrationViewModel.CanEdit)) ScheduleRoleNavigation();
    }

    private void ScheduleRoleNavigation()
    {
        if (_model is not { CanEdit: true } model) return;
        var revision = ++_navigationRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _navigationRevision || !ReferenceEquals(_model, model) || !model.CanEdit) return;
            if (IsWideLayout && model.ShowRoleList && model.SelectedRole is { } selected)
            {
                model.EditRoleCommand.Execute(selected);
                return;
            }

            var roleId = model.ShowRoleList ? null : model.SelectedRole?.Id;
            var next = (Editor: model.IsRoleEditorOpen, Members: model.IsRoleMembersOpen, RoleId: roleId);
            if (next == _navigation) return;
            var previous = _navigation;
            _navigation = next;
            if (next.Members)
            {
                RoleMembersScroll.Offset = default;
                RoleEditorTabs.SelectedItem = RoleMembersTab;
                RoleMembersTab.Focus();
            }
            else if (next.Editor)
            {
                if (previous.Members && previous.RoleId == roleId)
                {
                    if (RoleEditorTabs.SelectedItem == RoleMembersTab)
                        RoleEditorTabs.SelectedItem = _previousRoleTab ?? RolePermissionsTab;
                    (RoleEditorTabs.SelectedItem as TabItem)?.Focus();
                    return;
                }

                RoleProfileScroll.Offset = default;
                RolePermissionsScroll.Offset = default;
                RoleEditorTabs.SelectedItem = roleId is not null ? RolePermissionsTab : RoleProfileTab;
                RoleEditorHeading.Focus();
            }
            else
            {
                FocusRoleList(previous.RoleId);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnRoleTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!ReferenceEquals(args.Source, RoleEditorTabs) || _model is not { CanEdit: true } model) return;
        if (RoleEditorTabs.SelectedItem == RoleMembersTab)
        {
            _previousRoleTab = args.RemovedItems.OfType<TabItem>().FirstOrDefault();
            if (!model.IsRoleMembersOpen) model.ShowRoleMembersCommand.Execute(model.SelectedRole);
        }
        else if (model.IsRoleMembersOpen)
        {
            model.EditRoleCommand.Execute(model.SelectedRole);
        }
    }

    private void FocusRoleList(Guid? roleId)
    {
        if (roleId is { } id && AdministrationRoles.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Classes.Contains("roleOpen") &&
                    button.DataContext is AdministrationRoleRow row && row.Role.Id == id) is { } roleButton)
            roleButton.Focus();
        else
            NewRoleButton.Focus();
    }

    private void OnBackFromRoleMembers(object? sender, RoutedEventArgs args)
    {
        if (_model is not { MembersRole: { } memberRole } model) return;
        var current = model.Roles.FirstOrDefault(role => role.Id == memberRole.Id);
        if (current is not null) model.EditRoleCommand.Execute(current);
        else model.BackToRolesCommand.Execute(null);
    }

    private void OnRoleDeleteRequested(object? sender, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!RoleDeleteConfirmation.IsEffectivelyVisible) return;
            RoleDeleteConfirmation.BringIntoView();
            RoleDeleteCancelButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnRoleDeleteCancelled(object? sender, RoutedEventArgs args)
    {
        RoleDeleteButton.Focus();
    }

    private void OnRoleHandlePressed(object? sender, PointerPressedEventArgs args)
    {
        if (DataContext is not AdministrationViewModel { CanEdit: true } model ||
            sender is not Control { DataContext: AdministrationRoleRow option } handle ||
            !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var row = handle.GetVisualAncestors().OfType<Border>()
            .FirstOrDefault(item => item.Classes.Contains("adminRoleRow"));
        if (row is null || AdministrationRoles is not { } roles) return;
        ResetRoleDrag();
        _roleList = roles;
        if (!option.CanMove) return;
        _roleDrag.Begin(option, row, roles.GetVisualDescendants().OfType<Border>()
                .Where(item => item.Classes.Contains("adminRoleRow") &&
                               item.DataContext is AdministrationRoleRow { CanMove: true }),
            roles, args.GetPosition(roles).Y, model.FindMovableRoleIndex(option.Role.Id));
        _roleDragPointer = args.Pointer;
        handle.Focus();
        args.Pointer.Capture(this);
        args.Handled = true;
    }

    private void OnRolePointerMoved(object? sender, PointerEventArgs args)
    {
        if (_roleDragPointer != args.Pointer || !_roleDrag.IsActive ||
            _roleList is not { } roles) return;
        if (!_roleDrag.Update(args.GetPosition(roles).Y)) return;
        args.Handled = true;
    }

    private void OnRolePointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_roleDragPointer != args.Pointer) return;
        var option = _roleDrag.Item;
        var destination = _roleDrag.DropIndex;
        var commit = _roleDrag.IsDragging && DataContext is AdministrationViewModel { CanEdit: true };
        ResetRoleDrag();
        if (commit && option is not null && DataContext is AdministrationViewModel model)
            model.MoveRole(option.Role.Id, destination);
        args.Handled = true;
    }

    private void OnRoleHandleKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _roleDrag.IsActive)
        {
            ResetRoleDrag();
            args.Handled = true;
            return;
        }

        if (args.Key is not (Key.Up or Key.Down) ||
            sender is not Control { DataContext: AdministrationRoleRow option } ||
            DataContext is not AdministrationViewModel { CanEdit: true } model) return;
        model.MoveRoleByOffset(option.Role.Id, args.Key == Key.Up ? -1 : 1);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DataContext, model) || AdministrationRoles is not { } roles) return;
            roles.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(item =>
                    item.DataContext is AdministrationRoleRow row && row.Role.Id == option.Role.Id &&
                    item.Classes.Contains("roleDragHandle"))?.Focus();
        });
        args.Handled = true;
    }

    private void ResetRoleDrag()
    {
        var pointer = _roleDragPointer;
        _roleDragPointer = null;
        _roleDrag.Reset();
        _roleList = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
    }
}
