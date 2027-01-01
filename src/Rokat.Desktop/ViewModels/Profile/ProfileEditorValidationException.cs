namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Transports a localized draft validation failure to both settings and onboarding.</summary>
public sealed class ProfileEditorValidationException(string resourceKey) : Exception(resourceKey)
{
    public string ResourceKey { get; } = resourceKey;
}
