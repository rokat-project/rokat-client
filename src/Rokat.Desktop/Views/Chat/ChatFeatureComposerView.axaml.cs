using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Collections;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts channel-aware poll creation and record, preview and send controls for voice messages.</summary>
public sealed partial class ChatFeatureComposerView : UserControl
{
    private ViewModels.Chat.TextChatViewModel? _model;
    private IPointer? _dragPointer;
    private Models.Chat.PollDraftItem? _dragDraft;
    private readonly VerticalReorderDrag<Models.Chat.PollDraftOptionItem> _optionDrag = new();

    public ChatFeatureComposerView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ObserveModel();
        AttachedToVisualTree += (_, _) => ObserveModel();
        DetachedFromVisualTree += (_, _) =>
        {
            ResetDrag();
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = null;
        };
        AddHandler(PointerMovedEvent, OnOptionPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnOptionPointerReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => ResetDrag();
    }

    private void ObserveModel()
    {
        ResetDrag();
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        _model = DataContext as ViewModels.Chat.TextChatViewModel;
        if (_model is not null) _model.PropertyChanged += OnModelChanged;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.IsPollComposerOpen))
        {
            ResetDrag();
            if (_model?.IsPollComposerOpen == true) PollSettings.IsExpanded = false;
        }
        if (args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.PollErrorText) &&
            _model?.PollErrorText is { } error &&
            error.ResourceKey is "PollInvalidDeadline" or "PollAmbiguousDeadline")
        {
            PollSettings.IsExpanded = true;
            Dispatcher.UIThread.Post(ShowPollDeadline, DispatcherPriority.Loaded);
        }
        if (args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.IsCreatingPoll) &&
            _model is { IsCreatingPoll: false, IsPollComposerOpen: true, PollDraft.HasFieldErrors: true })
            Dispatcher.UIThread.Post(ShowInvalidPollField, DispatcherPriority.Loaded);
        if (args.PropertyName != nameof(ViewModels.Chat.TextChatViewModel.IsPollDraftDiscardRequested)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_model, sender) || _model is not { IsPollComposerOpen: true }) return;
            (_model.IsPollDraftDiscardRequested ? CancelPollDiscardButton : DiscardPollDraftButton).Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void OnAddPollOption(object? sender, RoutedEventArgs args)
    {
        var draft = _model?.PollDraft;
        if (draft is null) return;
        Dispatcher.UIThread.Post(() => FocusPollOption(draft, draft.Options.LastOrDefault()), DispatcherPriority.Loaded);
    }

    private void OnPollOptionKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None || !ReferenceEquals(args.Source, sender) ||
            sender is not TextBox { DataContext: Models.Chat.PollDraftOptionItem option } ||
            _model is not { IsCreatingPoll: false, PollDraft: { } draft }) return;
        var index = draft.Options.IndexOf(option);
        if (index < 0) return;
        if (index == draft.Options.Count - 1 && draft.CanAddOption && !string.IsNullOrWhiteSpace(option.Text))
            draft.AddOptionCommand.Execute(null);
        var next = index + 1 < draft.Options.Count ? draft.Options[index + 1] : option;
        Dispatcher.UIThread.Post(() => FocusPollOption(draft, next), DispatcherPriority.Loaded);
        args.Handled = true;
    }

    private void FocusPollOption(Models.Chat.PollDraftItem draft, Models.Chat.PollDraftOptionItem? option)
    {
        if (_model is not { IsPollComposerOpen: true } || !ReferenceEquals(_model.PollDraft, draft)) return;
        var input = PollOptions.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(box => ReferenceEquals(box.DataContext, option));
        input?.Focus(NavigationMethod.Tab);
        input?.BringIntoView();
    }

    private void OnPollBackdropPressed(object? sender, PointerPressedEventArgs args)
    {
        _model?.CancelPollComposerCommand.Execute(null);
        args.Handled = true;
    }

    private void ShowInvalidPollField()
    {
        if (_model is not { IsPollComposerOpen: true, PollDraft: { } draft }) return;
        var input = draft.HasQuestionError ? PollQuestionInput :
            PollOptions.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(box => box.DataContext is Models.Chat.PollDraftOptionItem { HasError: true });
        input?.Focus();
        if (input?.Parent is Control row) row.BringIntoView();
    }

    private void OnPollDeadlineSelectionChanged(object? sender, SelectionChangedEventArgs args) =>
        Dispatcher.UIThread.Post(ShowPollDeadline, DispatcherPriority.Loaded);

    private void OnPollDeadlineSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Height > args.PreviousSize.Height)
            Dispatcher.UIThread.Post(ShowPollDeadline, DispatcherPriority.Loaded);
    }

    private void ShowPollDeadline()
    {
        if (!PollSettings.IsExpanded || _model is not { IsPollComposerOpen: true, PollDraft: { } draft }) return;
        if (draft.HasDate) PollClosingDate.BringIntoView();
        else if (draft.HasDuration && draft.HasCustomDuration) PollCustomDuration.BringIntoView();
        else if (draft.HasDuration) PollDurationPreset.BringIntoView();
    }

    private void OnPollKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        if (_dragPointer is not null) ResetDrag();
        else if (_model is { IsPollDraftDiscardRequested: true }) _model.CancelPollDraftDiscardCommand.Execute(null);
        else _model?.CancelPollComposerCommand.Execute(null);
        args.Handled = true;
    }

    private void OnOptionHandlePressed(object? sender, PointerPressedEventArgs args)
    {
        if (_model is not { IsCreatingPoll: false, CanCreatePoll: true, PollDraft: { } draft } ||
            sender is not Control { DataContext: Models.Chat.PollDraftOptionItem option } handle ||
            !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var row = handle.GetVisualAncestors().OfType<Border>()
            .FirstOrDefault(item => item.Classes.Contains("pollOptionRow"));
        if (row is null) return;
        ResetDrag();
        _optionDrag.Begin(option, row, PollOptions.GetVisualDescendants().OfType<Border>()
                .Where(item => item.Classes.Contains("pollOptionRow") && item.DataContext is Models.Chat.PollDraftOptionItem),
            PollOptions, args.GetPosition(PollOptions).Y, draft.Options.IndexOf(option));
        _dragDraft = draft;
        _dragPointer = args.Pointer;
        handle.Focus();
        args.Pointer.Capture(this);
        args.Handled = true;
    }

    private void OnOptionPointerMoved(object? sender, PointerEventArgs args)
    {
        if (_dragPointer != args.Pointer || !_optionDrag.IsActive) return;
        if (!_optionDrag.Update(args.GetPosition(PollOptions).Y)) return;
        args.Handled = true;
    }

    private void OnOptionPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_dragPointer != args.Pointer) return;
        var draft = _dragDraft;
        var option = _optionDrag.Item;
        var destination = _optionDrag.DropIndex;
        var model = _model;
        var commit = _optionDrag.IsDragging && draft is not null && draft.Options.SequenceEqual(_optionDrag.Items);
        ResetDrag();
        if (commit && model is not null && ReferenceEquals(_model, model) && draft is not null && option is not null)
            model.MovePollOption(draft, option, destination);
        args.Handled = true;
    }

    private void OnOptionHandleKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Up or Key.Down) || sender is not Control { DataContext: Models.Chat.PollDraftOptionItem option } ||
            _model is not { IsCreatingPoll: false, CanCreatePoll: true } model) return;
        model.MovePollOptionByOffset(option, args.Key == Key.Up ? -1 : 1);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_model, model) || !model.IsPollComposerOpen) return;
            PollOptions.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(item => item.Focusable && ReferenceEquals(item.DataContext, option))?.Focus();
        });
        args.Handled = true;
    }

    private void ResetDrag()
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        _optionDrag.Reset();
        _dragDraft = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
    }
}
