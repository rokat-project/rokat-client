using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps the server cover and its framing in the appearance draft until saving.</summary>
public sealed partial class AdministrationViewModel
{
    private byte[]? _coverContent;
    private string _savedCoverColor = string.Empty;

    [ObservableProperty]
    public partial string CoverColorDraft { get; set; } = string.Empty;
    private string NormalizedCoverColor => CoverColorDraft.Trim().ToUpperInvariant();

    [RelayCommand]
    private void ResetCoverColor()
    {
        if (CanEdit) CoverColorDraft = string.Empty;
    }

    private bool _removeCover, _hasCoverCropDraft, _hasPublishedCover;
    private ProfileCropDto _savedCoverCrop = new();
    private Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? _coverCropEditor;
    private Func<CancellationToken, Func<Stream, CancellationToken, Task>, Task>? _coverSourcePicker;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCoverDraftImage), nameof(ShowPublishedCover))]
    public partial ProfileAvatarContent? CoverDraftContent { get; private set; }

    public bool HasCoverDraftImage => CoverDraftContent is not null;
    public bool ShowPublishedCover => !_removeCover && CoverDraftContent is null && _hasPublishedCover;
    public ProfileCropDto CoverDraftCrop { get; private set; } = new();

    public bool CanEditServerCover => CanEdit && !_removeCover &&
                                      (CoverDraftContent is not null || _hasPublishedCover);

    public void SetServerCoverCropEditor(
        Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? editor)
    {
        _coverCropEditor = editor;
    }

    internal void SetServerCoverSourcePicker(
        Func<CancellationToken, Func<Stream, CancellationToken, Task>, Task>? picker)
    {
        _coverSourcePicker = picker;
    }

    [RelayCommand]
    private async Task ChooseServerCoverAsync()
    {
        if (!CanEdit || _disposed || _coverSourcePicker is not { } picker) return;
        try
        {
            await picker(_lifetime.Token, (source, pickerToken) =>
                CanEdit && !pickerToken.IsCancellationRequested && ReferenceEquals(_coverSourcePicker, picker)
                    ? SelectCoverAsync(source, pickerToken)
                    : Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!_disposed && ReferenceEquals(_coverSourcePicker, picker)) ShowCoverFailure();
        }
    }

    private void ShowCoverFailure()
    {
        StatusIsError = true;
        Status = TextValue.Resource("ServerCoverFailed");
    }

    public Task SelectCoverAsync(Stream source) => SelectCoverAsync(source, CancellationToken.None);

    private Task SelectCoverAsync(Stream source, CancellationToken pickerLifetime)
    {
        return RunAsync(async () =>
        {
            if (_coverCropEditor is not { } editor) return;
            var cancellationToken = pickerLifetime.CanBeCanceled ? pickerLifetime : _lifetime.Token;
            try
            {
                var upload = await ServerCoverImageProcessor.ReadAsync(source, cancellationToken);
                var crop = await editor(upload, new ProfileCropDto(), cancellationToken);
                if (crop is null || _disposed || cancellationToken.IsCancellationRequested) return;
                ApplyCoverDraft(upload, crop, replaceSource: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanEditServerCover))]
    private Task EditServerCoverAsync()
    {
        return RunAsync(async () =>
        {
            if (_coverCropEditor is not { } editor) return;
            var source = CoverDraftContent;
            if (source is null)
            {
                var saved = await Client.ExecuteAsync(
                    (api, address, token, ct) => api.GetAdminCoverSourceAsync(address, token, ct), _lifetime.Token);
                if (saved.Version != _appearanceVersion)
                    throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Conflict);
                source = await ServerCoverImageProcessor.FromBytesAsync(saved.Content, _lifetime.Token);
            }

            var crop = await editor(source, CoverDraftCrop, _lifetime.Token);
            if (crop is null || _disposed) return;
            ApplyCoverDraft(source, crop, replaceSource: false);
        });
    }

    private void ApplyCoverDraft(ProfileAvatarContent source, ProfileCropDto crop, bool replaceSource)
    {
        if (!ServerBannerCropPolicy.IsValid(crop)) throw new InvalidDataException("Invalid server cover crop.");
        if (replaceSource) _coverContent = source.Bytes;
        CoverDraftCrop = crop;
        _hasCoverCropDraft = true;
        _removeCover = false;
        CoverDraftContent = source;
        OnPropertyChanged(nameof(CoverDraftCrop));
        OnPropertyChanged(nameof(ShowPublishedCover));
        RefreshFormCommands(FormChanges.Appearance);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveServerCover))]
    private void RemoveCover()
    {
        if (!CanRemoveServerCover) return;
        ClearCoverDraft();
        _removeCover = _hasPublishedCover;
        PreviewWithoutCover = false;
        OnPropertyChanged(nameof(ShowPublishedCover));
        RefreshFormCommands();
    }

    private void ClearCoverDraft()
    {
        _coverContent = null;
        _removeCover = false;
        _hasCoverCropDraft = false;
        CoverDraftCrop = _savedCoverCrop;
        CoverDraftContent = null;
        OnPropertyChanged(nameof(CoverDraftCrop));
        OnPropertyChanged(nameof(ShowPublishedCover));
    }
}
