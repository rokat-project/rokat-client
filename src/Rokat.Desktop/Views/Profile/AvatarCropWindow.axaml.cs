using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Edits an isolated avatar or banner crop and applies it without changing the source animation.</summary>
public sealed partial class AvatarCropWindow : Window
{
    public AvatarCropWindow()
    {
        InitializeComponent();
        DataContext = CropSurface;
        Opened += (_, _) => CropSurface.Focus();
        Closed += (_, _) => CropSurface.Release();
    }

    public AvatarCropWindow(ProfileAvatarContent content, IImage preview, ProfileCropDto crop, bool banner = false,
        bool square = false, string? titleKey = null, string? hintKey = null) : this()
    {
        if (banner)
        {
            Width = 680;
            Height = 470;
            Title = Strings.Get("ProfileBannerEditorTitle");
            EditorTitle.Text = Title;
            EditorHint.Text = Strings.Get("ProfileBannerEditorHint");
        }

        if (square)
        {
            Title = Strings.Get("ServerBannerEditorTitle");
            EditorTitle.Text = Title;
            EditorHint.Text = Strings.Get("UiImageEditorHint");
        }

        if (titleKey is not null)
        {
            Title = Strings.Get(titleKey);
            EditorTitle.Text = Title;
        }

        if (hintKey is not null) EditorHint.Text = Strings.Get(hintKey);

        CropSurface.IsBanner = banner;
        CropSurface.IsSquare = square;
        CropSurface.Load(content, preview, crop);
    }

    public async Task<ProfileCropDto?> ShowEditorAsync(Window owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resultTask = ShowDialog<ProfileCropDto?>(owner);
        await using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close();
        }));
        var result = await resultTask;
        token.ThrowIfCancellationRequested();
        return result;
    }

    private void OnReset(object? sender, RoutedEventArgs e)
    {
        CropSurface.Reset();
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        Close(CropSurface.Crop);
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is TextBlock && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }
}
