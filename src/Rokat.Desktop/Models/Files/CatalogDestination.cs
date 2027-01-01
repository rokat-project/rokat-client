using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Files;

public sealed record CatalogDestination(Guid? Id, TextValue Name, bool IsUnavailable = false);
