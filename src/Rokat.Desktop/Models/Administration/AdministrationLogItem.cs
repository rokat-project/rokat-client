using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats a server log entry for the live diagnostics list.</summary>
public sealed record AdministrationLogItem(AdminLogEntryDto Value)
{
    public TextValue Timestamp => TextValue.Raw("{0:HH:mm:ss}", Value.Timestamp.ToLocalTime());
    public TextValue Level => TextValue.Resource(Value.Level == "Warning" ? "UiWarning" : "AdminLogLevel" + Value.Level);
    public string Message => Value.Message;
}
