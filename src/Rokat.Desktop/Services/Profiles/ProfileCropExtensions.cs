namespace Rokat.Desktop.Services.Profiles;

/// <summary>Supplies the shared centered crop for profile media without stored framing.</summary>
internal static class ProfileCropExtensions
{
    private static readonly ProfileCropDto DefaultCrop = new();

    internal static ProfileCropDto OrDefaultCrop(this ProfileCropDto? crop) => crop ?? DefaultCrop;
}
