using System.Text.Json.Serialization;
using System.Windows.Media;
using Purgo.Core;

namespace Purgo.Models;

public sealed class InstalledProgram : ObservableObject
{
    public required string Name { get; init; }
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? InstallDate { get; init; }
    public string? InstallLocation { get; init; }
    public string? UninstallString { get; init; }
    public string? QuietUninstallString { get; init; }
    public string? ModifyPath { get; init; }
    public string? DisplayIcon { get; init; }
    public required string RegistryKey { get; init; }
    /// <summary>Extra duplicate/shadow uninstall registry keys (e.g., WOW6432Node or HKCU mirror) so all get cleaned.</summary>
    public List<string> AdditionalRegistryKeys { get; } = new();
    public string KeyName { get; init; } = "";
    public bool IsMsi { get; init; }
    public string? ProductCode { get; init; }
    public string Architecture { get; init; } = "";
    public bool IsPerUser { get; init; }
    public bool IsSystemComponent { get; init; }
    public bool IsUpdate { get; init; }
    public string InstallerType { get; init; } = "EXE";
    public string? HelpLink { get; init; }
    public string? WebSite { get; init; }
    public string? Comments { get; init; }
    public bool UninstallerMissing { get; init; }

    private long _sizeBytes;
    public long SizeBytes
    {
        get => _sizeBytes;
        set { if (Set(ref _sizeBytes, value)) OnPropertyChanged(nameof(SizeText)); }
    }

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    public string SizeText => SizeBytes > 0 ? Format.Size(SizeBytes) : "";
    public string DateText => Format.Date(InstallDate);
    public bool IsRecent => InstallDate is { } d && (DateTime.Now - d).TotalDays <= 7;
    public bool ShowNewBadge => IsRecent && !UninstallerMissing;
    public string Initial => Name.FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant();
    public string Scope => L.T(IsPerUser ? "Current user" : "All users");
    public bool CanRunQuiet => !string.IsNullOrWhiteSpace(QuietUninstallString) || IsMsi ||
                               InstallerType is "Inno Setup" or "NSIS" or "Squirrel" or "WiX Burn";
    public string? WebLink => WebSite ?? HelpLink;
}

public sealed class StoreApp : ObservableObject
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public required string FullName { get; init; }
    public string FamilyName { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public string InstallLocation { get; init; } = "";
    public string Signature { get; init; } = "";
    public bool NonRemovable { get; init; }

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    public bool IsSystem => Signature.Equals("System", StringComparison.OrdinalIgnoreCase);
    public string Initial => DisplayName.FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant();
    public string Source => L.T(IsSystem ? "System" : Signature.Equals("Store", StringComparison.OrdinalIgnoreCase) ? "Store" : "Sideloaded");
}

public enum LeftoverKind { Folder, File, RegistryKey, RegistryValue, Service, ScheduledTask, EnvPath, FileBackup }

public enum Confidence { Low, Medium, High }

public sealed class LeftoverItem : ObservableObject
{
    public required LeftoverKind Kind { get; init; }
    public required string Path { get; init; }
    public string? ValueName { get; init; }
    public string Category { get; init; } = "";
    public string Reason { get; init; } = "";
    public Confidence Confidence { get; init; }
    public string? OwnerProgram { get; set; }
    public string CategoryText => L.T(Category);
    public string ReasonText => L.T(Reason);

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private long _size;
    public long Size { get => _size; set { if (Set(ref _size, value)) OnPropertyChanged(nameof(SizeText)); } }

    public string SizeText => Size > 0 ? Format.Size(Size) : "";
    public bool IsRegistry => Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue or LeftoverKind.EnvPath;
    public bool IsFileSystem => Kind is LeftoverKind.Folder or LeftoverKind.File;

    public string DisplayPath => Kind switch
    {
        LeftoverKind.RegistryKey => Services.Reg.Short(Path),
        LeftoverKind.RegistryValue => Services.Reg.Short(Path) + "  →  " + (string.IsNullOrEmpty(ValueName) ? L.T("(Default)") : ValueName),
        LeftoverKind.EnvPath => "PATH  →  " + (ValueName ?? Path),
        LeftoverKind.Service => L.T("Service: ") + Path,
        LeftoverKind.ScheduledTask => L.T("Task: ") + Path,
        _ => Path
    };

    public string Glyph => Kind switch
    {
        LeftoverKind.Folder => "",
        LeftoverKind.File => "",
        LeftoverKind.RegistryKey => "",
        LeftoverKind.RegistryValue => "",
        LeftoverKind.EnvPath => "",
        LeftoverKind.Service => "\uE9F5",
        LeftoverKind.ScheduledTask => "",
        _ => ""
    };

    public string KindLabel => Kind switch
    {
        LeftoverKind.RegistryKey => "Key",
        LeftoverKind.RegistryValue => "Value",
        LeftoverKind.EnvPath => "PATH",
        LeftoverKind.ScheduledTask => "Task",
        _ => Kind.ToString()
    };

    public string Identity => $"{Kind}|{Path}|{ValueName}".ToLowerInvariant();
}

public sealed class StartupItem : ObservableObject
{
    public required string Name { get; init; }
    public required string Command { get; init; }
    private readonly string _location = "";
    public required string Location { get => L.T(_location); init => _location = value; }
    public string? RunKey { get; init; }
    public string? ShortcutPath { get; init; }
    public string? TaskPath { get; init; }
    public required string ApprovedKey { get; init; }
    public string ApprovedName { get; init; } = "";
    public string? TargetPath { get; init; }
    public string Publisher { get; init; } = "";
    public bool TargetMissing { get; init; }

    private bool _enabled;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    public string Initial => Name.FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant();
}

public sealed class JunkCategory : ObservableObject
{
    private readonly string _name = "", _description = "";
    public required string Name { get => L.T(_name); init => _name = value; }
    public required string Description { get => L.T(_description); init => _description = value; }
    public required string Group { get; init; }
    public required Func<JunkCategory, CancellationToken, (long Size, int Count)> Scan { get; init; }
    public required Func<JunkCategory, CancellationToken, (long Freed, int Failed)> Clean { get; init; }

    /// <summary>Files found by the last scan; filled by the scan delegate.</summary>
    public List<string> Files { get; } = new();

    private bool _isChecked = true;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private long _size;
    public long Size { get => _size; set { if (Set(ref _size, value)) OnPropertyChanged(nameof(SizeText)); } }

    private int _count;
    public int Count { get => _count; set { if (Set(ref _count, value)) OnPropertyChanged(nameof(SizeText)); } }

    private bool _scanned;
    public bool Scanned { get => _scanned; set { if (Set(ref _scanned, value)) OnPropertyChanged(nameof(SizeText)); } }

    private bool _busy;
    public bool Busy { get => _busy; set => Set(ref _busy, value); }

    public string SizeText => !Scanned ? "—" : Size > 0 ? Format.Size(Size) : Count > 0 ? Format.Count(Count, "item") : L.T("Clean");
}

public sealed class ExtensionItem : ObservableObject
{
    public required string Browser { get; init; }
    public required string Profile { get; init; }
    public required string ProfileDir { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public required string Path { get; init; }
    public bool IsFirefox { get; init; }
    public string ProcessName { get; init; } = "";

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    public string Initial => Name.FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant();
}

public sealed class ShredItem : ObservableObject
{
    public required string Path { get; init; }
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public bool IsOnSsd { get; init; }
    public string SizeText => Format.Size(Size);
    public string Glyph => IsFolder ? "" : "";

    private string _status = L.T("Queued");
    public bool Done { get; set; }
    public string Status { get => _status; set => Set(ref _status, value); }
}

public sealed class TraceItem
{
    public LeftoverKind Kind { get; set; }
    public string Path { get; set; } = "";
    public string? ValueName { get; set; }
}

public sealed class TraceRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Created { get; set; }
    public string? UninstallKey { get; set; }
    public string? ProgramName { get; set; }
    public List<TraceItem> Items { get; set; } = new();

    [JsonIgnore] public int FileCount => Items.Count(i => i.Kind is LeftoverKind.File or LeftoverKind.Folder);
    [JsonIgnore] public int RegistryCount => Items.Count(i => i.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue or LeftoverKind.EnvPath);
    [JsonIgnore] public int OtherCount => Items.Count - FileCount - RegistryCount;
    [JsonIgnore] public string CreatedText => Format.DateTime(Created);
}

public sealed class BackupEntry
{
    public LeftoverKind Kind { get; set; }
    public string Path { get; set; } = "";
    public string? ValueName { get; set; }
    public string? File { get; set; }
    public string? Note { get; set; }
}

public sealed class BackupSession
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTime Created { get; set; }
    public List<BackupEntry> Entries { get; set; } = new();

    [JsonIgnore] public string Folder { get; set; } = "";
    [JsonIgnore] public string CreatedText => Format.DateTime(Created);
    [JsonIgnore] public int RestorableCount => Entries.Count(e => e.File != null);
    [JsonIgnore] public string Summary =>
        $"{Format.Count(Entries.Count(e => e.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue or LeftoverKind.Service or LeftoverKind.EnvPath), "registry item")}, " +
        $"{Format.Count(Entries.Count(e => e.Kind is LeftoverKind.File or LeftoverKind.Folder or LeftoverKind.FileBackup), "file item")}";
}

public sealed class RestorePointInfo
{
    public int Sequence { get; init; }
    public string Description { get; init; } = "";
    public DateTime Created { get; init; }
    public string Type { get; init; } = "";
    public string CreatedText => Format.DateTime(Created);
}

public sealed class HistoryEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string ProgramName { get; set; } = "";
    public string Mode { get; set; } = "";
    public int ItemsRemoved { get; set; }
    public int ItemsFailed { get; set; }
    public int ScheduledOnReboot { get; set; }
    public long FreedBytes { get; set; }
    public string? BackupId { get; set; }

    [JsonIgnore] public string TimeText => Format.DateTime(Timestamp);
    [JsonIgnore] public string Summary =>
        Format.Count(ItemsRemoved, "item") +
        (FreedBytes > 0 ? $" · {Format.Size(FreedBytes)}" : "") +
        (ScheduledOnReboot > 0 ? $" · {L.F("{0} on reboot", ScheduledOnReboot)}" : "") +
        (ItemsFailed > 0 ? $" · {L.F("{0} failed", ItemsFailed)}" : "");
}
