using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Files;

public sealed record CatalogBreadcrumb(Guid? Id, TextValue Name, bool IsCurrent);
