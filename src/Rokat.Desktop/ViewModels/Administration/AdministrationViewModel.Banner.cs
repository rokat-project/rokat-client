using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps banner selection and removal as a draft until the complete server appearance is saved.</summary>
public sealed partial class AdministrationViewModel
{
    private byte[]? _bannerContent;
    private bool _removeBanner;
    private bool _hasBannerCropDraft, _hasPublishedBanner;
    private ProfileAvatarContent? _bannerSource;
    private ProfileCropDto _savedBannerCrop = new();
    private Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? _bannerCropEditor;
    private Func<CancellationToken, Func<Stream, CancellationToken, Task>, Task>? _bannerSourcePicker;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppearancePreviewInitials), nameof(AppearanceWebsiteInitials))]
    public partial Servers.ServerDetailsViewModel? BannerPreview { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBannerDraftImage), nameof(ShowPublishedBanner))]
    public partial Bitmap? BannerDraftImage { get; private set; }

    public bool HasBannerDraftImage => BannerDraftImage is not null;
    public bool ShowPublishedBanner => !_removeBanner && BannerDraftImage is null;
    public ProfileCropDto BannerDraftCrop { get; private set; } = new();
    public bool CanEditServerBanner => CanEdit && !_removeBanner && (_bannerSource is not null || _hasPublishedBanner);

    public void SetServerBannerCropEditor(
        Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? editor)
    {
        _bannerCropEditor = editor;
    }

    internal void SetServerBannerSourcePicker(
        Func<CancellationToken, Func<Stream, CancellationToken, Task>, Task>? picker)
    {
        _bannerSourcePicker = picker;
    }

    [RelayCommand]
    private async Task ChooseServerBannerAsync()
    {
        if (!CanEdit || _disposed || _bannerSourcePicker is not { } picker) return;
        try
        {
            await picker(_lifetime.Token, (source, pickerToken) =>
                CanEdit && !pickerToken.IsCancellationRequested && ReferenceEquals(_bannerSourcePicker, picker)
                    ? SelectBannerAsync(source, pickerToken)
                    : Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!_disposed && ReferenceEquals(_bannerSourcePicker, picker)) ShowBannerFailure();
        }
    }

    private void ShowBannerFailure()
    {
        StatusIsError = true;
        Status = TextValue.Resource("ServerBannerFailed");
    }

    public Task SelectBannerAsync(Stream source) => SelectBannerAsync(source, CancellationToken.None);

    private Task SelectBannerAsync(Stream source, CancellationToken pickerLifetime)
    {
        return RunAsync(async () =>
        {
            if (_bannerCropEditor is not { } editor) return;
            var cancellationToken = pickerLifetime.CanBeCanceled ? pickerLifetime : _lifetime.Token;
            try
            {
                var upload = await ServerBannerImageProcessor.ReadAsync(source, cancellationToken);
                var crop = await editor(upload, new ProfileCropDto(), cancellationToken);
                if (crop is null || _disposed || cancellationToken.IsCancellationRequested) return;
                await ApplyBannerDraftAsync(upload, crop, replaceSource: true, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanEditServerBanner))]
    private Task EditServerBannerAsync()
    {
        return RunAsync(async () =>
        {
            if (_bannerCropEditor is not { } editor) return;
            var source = _bannerSource;
            if (source is null)
            {
                var saved = await Client.ExecuteAsync(
                    (api, address, token, ct) => api.GetAdminBannerSourceAsync(address, token, ct), _lifetime.Token);
                if (saved.Version != _appearanceVersion)
                    throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Conflict);
                source = await ServerBannerImageProcessor.FromBytesAsync(saved.Content, _lifetime.Token);
            }

            var crop = await editor(source, BannerDraftCrop, _lifetime.Token);
            if (crop is null || _disposed) return;
            await ApplyBannerDraftAsync(source, crop, replaceSource: false, _lifetime.Token);
        });
    }

    private async Task ApplyBannerDraftAsync(ProfileAvatarContent source, ProfileCropDto crop,
        bool replaceSource, CancellationToken cancellationToken)
    {
        if (!ServerBannerCropPolicy.IsValid(crop)) throw new InvalidDataException("Invalid square crop.");
        var bitmap = await AvatarImageProcessor.DecodeAsync(source.Bytes, cancellationToken, true);
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            bitmap.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        if (replaceSource) _bannerContent = source.Bytes;
        _bannerSource = source;
        BannerDraftCrop = crop;
        _hasBannerCropDraft = true;
        _removeBanner = false;
        BannerDraftImage?.Dispose();
        BannerDraftImage = bitmap;
        OnPropertyChanged(nameof(BannerDraftCrop));
        OnPropertyChanged(nameof(ShowPublishedBanner));
        RefreshFormCommands(FormChanges.Appearance);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveServerBanner))]
    private void RemoveBanner()
    {
        if (!CanRemoveServerBanner) return;
        ClearBannerDraft();
        _removeBanner = _hasPublishedBanner;
        OnPropertyChanged(nameof(ShowPublishedBanner));
        RefreshFormCommands();
    }

    private void ClearBannerDraft()
    {
        _bannerContent = null;
        _removeBanner = false;
        _hasBannerCropDraft = false;
        _bannerSource = null;
        BannerDraftCrop = _savedBannerCrop;
        BannerDraftImage?.Dispose();
        BannerDraftImage = null;
        OnPropertyChanged(nameof(BannerDraftCrop));
        OnPropertyChanged(nameof(ShowPublishedBanner));
    }
}
