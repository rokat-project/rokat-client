using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses administration glyphs from the view's semantic state.</summary>
public static class AdministrationIconConverters
{
    public static FuncValueConverter<string, LucideIconKind> SectionToIcon { get; } =
        new(section => section switch
        {
            "overview" => LucideIconKind.LayoutDashboard,
            "general" or "security" => LucideIconKind.Settings,
            "connection" => LucideIconKind.Link2,
            "media" => LucideIconKind.Headphones,
            "performance" => LucideIconKind.Activity,
            "integrations" => LucideIconKind.Puzzle,
            "dataRetention" or "fileLimits" or "files" => LucideIconKind.HardDrive,
            "network" => LucideIconKind.Globe,
            "adminParticipants" => LucideIconKind.UsersRound,
            "roles" => LucideIconKind.Shield,
            "bans" => LucideIconKind.Gavel,
            "audit" => LucideIconKind.RotateCcwClock,
            "automod" => LucideIconKind.Shield,
            "appearance" => LucideIconKind.Palette,
            "appearanceAccents" => LucideIconKind.Palette,
            "appearanceEmojis" => LucideIconKind.FaceSlightlySmiling,
            "diagnostics" => LucideIconKind.Wrench,
            _ => LucideIconKind.List
        });

    public static FuncValueConverter<string, LucideIconKind> MetricToIcon { get; } =
        new(metric => metric switch
        {
            "process.working_set_bytes" or "process.private_memory_bytes" or "sfu.memory_bytes" => LucideIconKind.MemoryStick,
            "process.cpu_percent" or "process.cpu_cores" or "sfu.cpu_percent" or "sfu.cpu_cores" => LucideIconKind.Cpu,
            string name when name.StartsWith("sfu.", StringComparison.Ordinal) => LucideIconKind.Headphones,
            string name when name.StartsWith("database.", StringComparison.Ordinal) => LucideIconKind.Server,
            string name when name.StartsWith("chat.", StringComparison.Ordinal) => LucideIconKind.MessageSquare,
            "storage.available_bytes" => LucideIconKind.HardDrive,
            _ => LucideIconKind.Activity
        });

    public static FuncValueConverter<string, LucideIconKind> PermissionGroupToIcon { get; } =
        new(key => key switch
        {
            "UiChannels" => LucideIconKind.Hash,
            "UiMessages" => LucideIconKind.MessageSquare,
            "UiVoiceAndVideo" => LucideIconKind.Headphones,
            "UiFiles" => LucideIconKind.Files,
            "AdminPermissionGroupServer" => LucideIconKind.Server,
            _ => LucideIconKind.Shield
        });

    public static FuncValueConverter<string, LucideIconKind> AuditActionToIcon { get; } =
        new(action => AdministrationAuditItem.ActionName(action ?? string.Empty) switch
        {
            var name when name.Contains("Role", StringComparison.Ordinal) => LucideIconKind.ShieldCheck,
            var name when name.Contains("Channel", StringComparison.Ordinal) => LucideIconKind.Hash,
            var name when name.Contains("Link", StringComparison.Ordinal) => LucideIconKind.Link2,
            var name when name.Contains("Ban", StringComparison.Ordinal) => LucideIconKind.Gavel,
            _ => LucideIconKind.RotateCcwClock
        });

    public static FuncValueConverter<BotIntegrationItem, LucideIconKind> BotStatusToIcon { get; } =
        new(bot => bot is { IsDisabled: true } ? LucideIconKind.Pause :
            bot?.Source.IsOnline == true ? LucideIconKind.Check : LucideIconKind.Unplug);

    public static FuncValueConverter<string?, LucideIconKind> AdminUserSectionToIcon { get; } =
        new(section => section switch
        {
            "diagnostics" => LucideIconKind.Info,
            "roles" => LucideIconKind.BadgeCheck,
            _ => LucideIconKind.ShieldExclamationPoint
        });

    public static FuncValueConverter<AutoModTrigger, LucideIconKind> AutoModTriggerToIcon { get; } =
        new(trigger => trigger switch
        {
            AutoModTrigger.CustomKeywords => LucideIconKind.ScanText,
            AutoModTrigger.SimpleSpam => LucideIconKind.ShieldCheck,
            _ => LucideIconKind.AtSign
        });
}
