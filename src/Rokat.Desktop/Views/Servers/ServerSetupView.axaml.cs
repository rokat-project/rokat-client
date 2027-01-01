using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Servers;
using Rokat.Desktop.Views.Profile;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Adapts the setup form and connects validation focus and image editing to the view.</summary>
public sealed partial class ServerSetupView : UserControl
{
    private const double StackedSettingsWidth = 680;

    private ServerSetupViewModel? _viewModel;
    private CancellationTokenSource? _viewLifetime;
    private bool _areSettingsStacked;

    public ServerSetupView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ObserveModel();
        AttachedToVisualTree += (_, _) => ObserveModel();
        DetachedFromVisualTree += (_, _) => StopObservingModel();
    }

    private void ObserveModel()
    {
        StopObservingModel();
        if (!this.IsAttachedToVisualTree() || DataContext is not ServerSetupViewModel model) return;
        _viewModel = model;
        _viewLifetime = new CancellationTokenSource();
        _viewModel.SetImagePicker(PickImageAsync);
        _viewModel.SetCropEditor(EditImageCropAsync);
        _viewModel.PropertyChanged += OnModelChanged;
        _viewModel.ValidationFocusRequested += FocusValidationField;
        _viewModel.Channels.CollectionChanged += OnChannelsChanged;
        SetupScroll.Offset = default;
    }

    private void StopObservingModel()
    {
        if (_viewModel is not { } model) return;
        model.PropertyChanged -= OnModelChanged;
        model.ValidationFocusRequested -= FocusValidationField;
        model.Channels.CollectionChanged -= OnChannelsChanged;
        model.SetImagePicker(null);
        model.SetCropEditor(null);
        _viewLifetime?.Cancel();
        _viewLifetime?.Dispose();
        _viewLifetime = null;
        _viewModel = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not ServerSetupViewModel model) return;
        if (args.PropertyName != nameof(ServerSetupViewModel.CurrentStep)) return;

        SetupScroll.Offset = default;
        var step = model.CurrentStep;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(model, _viewModel) || model.CurrentStep != step) return;
            UiMotion.Reveal(StepContent, MotionEffect.Fade);
            if (model.IsEditingEnabled) StepHeading.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnPageContentSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        var stackSettings = args.NewSize.Width < StackedSettingsWidth;
        if (stackSettings == _areSettingsStacked) return;
        _areSettingsStacked = stackSettings;
        SettingsColumns.ColumnDefinitions[1].Width = stackSettings ? new GridLength(0) : GridLength.Star;
        SettingsColumns.ColumnSpacing = stackSettings ? 0 : 28;
        Grid.SetColumn(OptionalRoles, stackSettings ? 0 : 1);
        Grid.SetRow(OptionalRoles, stackSettings ? 1 : 0);
    }

    private void FocusValidationField(string field)
    {
        if (_viewModel is not { } model) return;
        var step = model.CurrentStep;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_viewModel, model) || model.CurrentStep != step) return;
            var target = field switch
            {
                "name" => ServerNameInput,
                "password.required" or "password.length" => ServerPasswordInput,
                "channels" => model.Channels.All(channel => !channel.IsText)
                    ? AddTextChannelButton
                    : AddVoiceChannelButton,
                "channels.name" => (Control?)FindChannelInput(model.Channels
                    .FirstOrDefault(channel => string.IsNullOrWhiteSpace(channel.Name))) ?? OptionalChannels,
                "iconcrop" => ChooseSetupIcon,
                "bannercrop" => ChooseSetupBanner,
                _ => StepHeading
            };
            target.Focus();
            target.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnChannelsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action != NotifyCollectionChangedAction.Add ||
            args.NewItems?[0] is not ServerSetupChannelViewModel channel ||
            _viewModel is not { IsEditingEnabled: true, IsChannelsStep: true } model)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_viewModel, model) || !model.IsEditingEnabled || !model.IsChannelsStep)
                return;
            var input = FindChannelInput(channel);
            if (input?.Focus() != true) return;
            input.SelectAll();
            input.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private TextBox? FindChannelInput(ServerSetupChannelViewModel? channel) => channel is null ? null :
        ChannelsList.ContainerFromItem(channel)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();

    private async Task<string?> PickImageAsync(string kind, CancellationToken cancellationToken)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return null;
        var imageTypes = new FilePickerFileType("PNG, JPEG, WebP, GIF")
        {
            Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"],
            MimeTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"]
        };
        var files = await owner.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = [imageTypes]
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return files is [{ } first, ..] ? first.Path : null;
    }

    private Task<ProfileCropDto?> EditImageCropAsync(ProfileAvatarContent content,
        ProfileCropDto crop, bool square, CancellationToken cancellationToken)
    {
        return this.EditImageCropAsync(content, crop, _viewLifetime?.Token, banner: !square,
            square, titleKey: square ? "ServerBannerEditorTitle" : "ServerCoverEditorTitle",
            hintKey: "UiImageEditorHint",
            token: cancellationToken);
    }
}
