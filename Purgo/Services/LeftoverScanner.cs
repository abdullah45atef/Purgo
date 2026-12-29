using Purgo.Core;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Purgo.Models;

namespace Purgo.Services;

/// <summary>What the scanner looks for. Built from a program before it is uninstalled.</summary>
public sealed class ScanTarget
{
    public string Name { get; set; } = "";
    public string? Publisher { get; set; }
    public List<string> InstallPaths { get; } = new();
    public string? UninstallKey { get; set; }
    public List<string> AdditionalUninstallKeys { get; } = new();
    public string? KeyName { get; set; }
    public string? ProductCode { get; set; }
    public string? PackageFamilyName { get; set; }
    public string? PackageFullName { get; set; }
    public string? PackageName { get; set; }
    public HashSet<string> ExeNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ScanTarget FromProgram(InstalledProgram p)
    {
        var t = new ScanTarget
        {
            Name = p.Name,
            Publisher = p.Publisher,
            UninstallKey = p.RegistryKey,
            KeyName = p.KeyName,
            ProductCode = p.ProductCode,
        };
        t.AdditionalUninstallKeys.AddRange(p.AdditionalRegistryKeys);
        if (!string.IsNullOrWhiteSpace(p.InstallLocation)) t.AddPath(p.InstallLocation);
        var icon = ProgramInventory.IconPath(p.DisplayIcon);
        if (icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) t.ExeNames.Add(Path.GetFileName(icon));
        return t;
    }

    public static ScanTarget FromStoreApp(StoreApp app)
    {
        var t = new ScanTarget
        {
            Name = app.DisplayName,
            Publisher = app.Publisher,
            PackageFamilyName = app.FamilyName,
            PackageFullName = app.FullName,
            PackageName = app.Name,
        };
        if (!string.IsNullOrWhiteSpace(app.InstallLocation) &&
            !app.InstallLocation.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            t.AddPath(app.InstallLocation);
        return t;
    }

    public void AddPath(string path)
    {
        var clean = ProgramInventory.CleanPath(path);
        if (clean == null || LeftoverScanner.IsProtectedDirectory(clean)) return;
        if (!InstallPaths.Contains(clean, StringComparer.OrdinalIgnoreCase)) InstallPaths.Add(clean);
        CollectExeNames(clean);
    }

    /// <summary>Remembers executable names while the folder still exists, so references can be found after it is gone.</summary>
    private void CollectExeNames(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
            foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", opts).Take(300))
            {
                var n = Path.GetFileName(exe);
                if (!n.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) ExeNames.Add(n);
            }
        }
        catch { }
    }
}

/// <summary>
/// Finds files, folders, registry keys and other objects left behind by a program.
/// Every candidate passes through protection, exclusion, and sibling-program collision checks before being reported.
/// </summary>
public sealed class LeftoverScanner
{
    private enum Match { None, Partial, Exact }

    private readonly ScanTarget _t;
    private readonly ScanMode _mode;
    private readonly Action<string> _status;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, LeftoverItem> _found = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _names = new();
    private readonly HashSet<string> _secondaryNames = new();
    private readonly string? _publisher;
    private readonly List<string> _paths;
    private readonly HashSet<string> _otherProgramPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _otherProgramNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _otherUninstallKeys = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "application", "bin", "program", "programs", "software", "setup", "install", "installer",
        "update", "updater", "uninstall", "tools", "tool", "common", "shared", "data", "cache", "temp", "tmp",
        "config", "settings", "files", "microsoft", "windows", "system", "driver", "drivers", "runtime", "service",
        "services", "helper", "client", "plugin", "plugins", "x64", "x86", "current", "default", "user", "users",
        "local", "new", "free", "pro", "lite", "portable", "beta", "launcher", "desktop", "google", "intel",
        "nvidia", "amd", "logs", "log", "documents", "downloads", "packages", "components", "resources", "lib",
        "adobe", "apple", "oracle", "valve", "mozilla"
    };

    private static readonly HashSet<string> ProtectedLeafNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Common Files", "WindowsApps", "Microsoft.NET", "Packages", "Temp", "Programs",
        "Package Cache", "dotnet", "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows NT",
        "WindowsPowerShell", "Internet Explorer", "Windows Mail", "Windows Media Player", "Windows Photo Viewer",
        "Windows Sidebar", "Windows Security", "Reference Assemblies", "MSBuild", "Microsoft Shared",
        "Uninstall Information", "Installer", "ModifiableWindowsApps", "Application Data", "Desktop", "Start Menu",
        "Templates", "Microsoft Help", "Windows Kits", "Microsoft SDKs", "Startup", "Accessories",
        "Administrative Tools", "Maintenance", "System Tools", "Accessibility", "Windows PowerShell", "regid.1991-06.com.microsoft",
        "ssh", "USOShared", "USOPrivate", "SoftwareDistribution", "Comms", "Crypto", "Mozilla Maintenance Service"
    };

    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "EventLog", "RpcSs", "wuauserv", "TrustedInstaller", "LanmanServer", "LanmanWorkstation",
        "Dnscache", "Dhcp", "BFE", "MpsSvc", "SecurityHealthService", "Schedule", "PlugPlay", "Power",
        "ProfSvc", "SamSs", "Themes", "UserManager", "VaultSvc", "Winmgmt", "WSearch", "Spooler", "AudioSrv",
        "BITS", "CryptSvc", "DcomLaunch", "LSM", "Netman", "NlaSvc", "nsi", "Tcpip", "AFD", "NTFS"
    };

    private static readonly Lazy<HashSet<string>> ProtectedDirs = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p)) set.Add(p.TrimEnd('\\')); }
        foreach (Environment.SpecialFolder f in Enum.GetValues(typeof(Environment.SpecialFolder)))
        {
            try { Add(Environment.GetFolderPath(f)); } catch { }
        }
        Add(AppPaths.LocalLow);
        Add(Path.Combine(AppPaths.Local, "Programs"));
        Add(AppPaths.Temp);
        Add(Path.Combine(AppPaths.Windows, "Temp"));
        Add(Path.GetDirectoryName(AppPaths.UserProfile));
        Add(Path.Combine(AppPaths.UserProfile, "Downloads"));
        Add(Path.Combine(AppPaths.UserProfile, "Saved Games"));
        Add(Path.Combine(AppPaths.UserProfile, "OneDrive"));
        Add(Path.Combine(AppPaths.ProgramData, "Microsoft"));
        Add(Path.Combine(AppPaths.ProgramData, "Package Cache"));
        foreach (var drive in DriveInfo.GetDrives()) Add(drive.Name);
        return set;
    });

    private static readonly HashSet<string> ProtectedKeyLeaves = new(StringComparer.OrdinalIgnoreCase)
    {
        "SOFTWARE", "Microsoft", "Windows", "Windows NT", "CurrentVersion", "Classes", "CLSID", "Policies", "WOW6432Node",
        "Uninstall", "Run", "RunOnce", "App Paths", "Services", "Explorer", "Clients", "RegisteredApplications",
        "Installer", "ODBC", "Interface", "TypeLib", "AppID", "Local Settings", "Wow6432Node", "Control", "Enum",
        "CurrentControlSet", "SYSTEM", "Shell", "ShellEx", "Components", "Products", "Features", "UserData", "Khronos",
        "Environment", "ContextMenuHandlers", "Directory", "Folder", "Drive", "*"
    };

    private static readonly Regex EditionSuffixRx = new(
        @"\s+\b(community|professional|pro|enterprise|ultimate|standard|home|edition|desktop|client|studio|app|browser|player|launcher|preview|canary|beta|nightly|insider|setup|for windows)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public LeftoverScanner(ScanTarget target, ScanMode mode, Action<string> status, CancellationToken ct,
        IEnumerable<InstalledProgram>? otherInstalledPrograms = null)
    {
        _t = target;
        _mode = mode;
        _status = status;
        _ct = ct;

        string clean = CleanName(target.Name);
        string pub = CleanPublisher(target.Publisher ?? "");
        _publisher = Normalize(pub) is { Length: >= 3 } np ? np : null;

        AddName(clean);
        if (pub.Length > 0 && clean.StartsWith(pub + " ", StringComparison.OrdinalIgnoreCase))
            AddName(clean[(pub.Length + 1)..]);

        // Add stripped base name as secondary match (e.g. "PyCharm Community Edition" -> "PyCharm", "Telegram Desktop" -> "Telegram").
        string core = EditionSuffixRx.Replace(clean, "").Trim(' ', '-', '_', '.', ',');
        if (!string.IsNullOrWhiteSpace(core) && !core.Equals(clean, StringComparison.OrdinalIgnoreCase))
            AddSecondaryName(core);

        // For Store apps, also include the English package name suffix (e.g. "Microsoft.WindowsCalculator" -> "WindowsCalculator").
        if (!string.IsNullOrWhiteSpace(target.PackageName))
        {
            var pkgParts = target.PackageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (pkgParts.Length > 1) AddName(pkgParts[^1]);
            else AddName(target.PackageName);
        }

        foreach (var path in target.InstallPaths)
        {
            var leaf = Path.GetFileName(path);
            if (IsGenericFolder(leaf)) leaf = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            if (!ProtectedLeafNames.Contains(leaf)) AddName(leaf);
        }

        if (!string.IsNullOrWhiteSpace(target.KeyName) && !target.KeyName.StartsWith('{'))
        {
            string key = CleanName(target.KeyName);
            AddName(pub.Length > 0 && key.StartsWith(pub + " ", StringComparison.OrdinalIgnoreCase) ? key[(pub.Length + 1)..] : key);
        }

        // CRITICAL FIX: Only remove _publisher from _names when we STILL have other distinct product names.
        // Apps whose name IS their publisher (Discord / Discord Inc., Zoom, Notion, AnyDesk, Bitwarden, Obsidian...)
        // previously ended up with an EMPTY _names set and missed every AppData/ProgramData/Registry leftover!
        if (_publisher != null && _names.Count > 1)
            _names.Remove(_publisher);
        else if (_publisher != null && _names.Count == 1 && _names.Contains(_publisher) && GenericNames.Contains(_publisher))
            _names.Remove(_publisher);

        _paths = target.InstallPaths.Where(p => !IsProtectedDirectory(p)).ToList();

        // Record sibling installed programs to avoid wiping shared folders/keys of another version (e.g. Python 3.11 vs 3.12).
        if (otherInstalledPrograms != null)
        {
            var ownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (target.UninstallKey != null) ownKeys.Add(target.UninstallKey);
            foreach (var k in target.AdditionalUninstallKeys) ownKeys.Add(k);

            foreach (var other in otherInstalledPrograms)
            {
                if (ownKeys.Contains(other.RegistryKey)) continue;
                _otherUninstallKeys.Add(other.RegistryKey);
                foreach (var k in other.AdditionalRegistryKeys) _otherUninstallKeys.Add(k);
                if (!string.IsNullOrWhiteSpace(other.InstallLocation))
                    _otherProgramPaths.Add(other.InstallLocation.TrimEnd('\\'));
                string oc = Normalize(CleanName(other.Name));
                if (oc.Length >= 3) _otherProgramNames.Add(oc);
            }
        }
    }

    // ── Name handling ────────────────────────────────────────────────────

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    public static string CleanName(string name)
    {
        string n = Regex.Replace(name, @"\s*[\(\[].*?[\)\]]", " ");
        n = Regex.Replace(n, @"\b(x64|x86|amd64|arm64|64-bit|32-bit|64 bit|32 bit|win64|win32)\b", " ", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s+v?\d+(\.\d+)+.*$", "");
        n = Regex.Replace(n, @"\s+(version|ver\.?)\s*\d.*$", "", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s{2,}", " ");
        return n.Trim(' ', '-', '_', '.', ',');
    }

    public static string CleanPublisher(string publisher)
    {
        string p = Regex.Replace(publisher,
            @"[,\.]?\s*\b(inc|llc|ltd|limited|corp|corporation|co|company|gmbh|ag|s\.?a|s\.?r\.?o|b\.?v|pty|plc|technologies|software|systems|ab|oy|as|foundation)\b\.?",
            "", RegexOptions.IgnoreCase);
        return Regex.Replace(p, @"\s{2,}", " ").Trim(' ', ',', '.', '-');
    }

    private void AddName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        var n = Normalize(s);
        if (n.Length >= 3 && !GenericNames.Contains(n) && !Regex.IsMatch(n, @"^\d+$")) _names.Add(n);
    }

    private void AddSecondaryName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        var n = Normalize(s);
        if (n.Length >= 4 && !GenericNames.Contains(n) && !Regex.IsMatch(n, @"^\d+$") && !_names.Contains(n))
            _secondaryNames.Add(n);
    }

    private static bool IsGenericFolder(string leaf) =>
        GenericNames.Contains(leaf) || Regex.IsMatch(leaf, @"^v?\d+(\.\d+)*$") || leaf.Length <= 2;

    private Match MatchName(string raw, bool insidePublisher = false)
    {
        var n = Normalize(raw);
        if (n.Length < 3) return Match.None;
        if (_names.Contains(n)) return Match.Exact;
        if (insidePublisher && _secondaryNames.Contains(n)) return Match.Exact;
        if (_mode == ScanMode.Safe) return Match.None;

        foreach (var c in _names)
        {
            if (c.Length >= 5 && n.StartsWith(c)) return Match.Partial;
            if (_mode == ScanMode.Advanced && c.Length >= 6 && n.Contains(c)) return Match.Partial;
        }
        foreach (var c in _secondaryNames)
        {
            if (n == c) return Match.Partial;
            if (c.Length >= 5 && n.StartsWith(c)) return Match.Partial;
        }
        return Match.None;
    }

    /// <summary>
    /// Inside a publisher folder the product is normally named without the publisher ("Microsoft\Edge").
    /// A name that repeats it ("Microsoft\MicrosoftEdge") is often someone else's, so it needs review.
    /// </summary>
    private Match DemoteRepeatedPublisher(Match m, string childName) =>
        m == Match.Exact && _publisher != null && !_names.Contains(_publisher) && Normalize(childName).StartsWith(_publisher)
            ? Match.Partial
            : m;

    private bool IsPublisher(string raw) => _publisher != null && Normalize(raw) == _publisher;

    private bool CollidesWithSiblingProgram(string pathOrName, bool isPath)
    {
        if (isPath)
        {
            string clean = pathOrName.TrimEnd('\\');
            foreach (var other in _otherProgramPaths)
            {
                if (clean.Equals(other, StringComparison.OrdinalIgnoreCase) ||
                    other.StartsWith(clean + "\\", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        string norm = Normalize(pathOrName);
        return _otherProgramNames.Contains(norm);
    }

    private bool RefersToInstall(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || _paths.Count == 0) return false;
        string expanded = Environment.ExpandEnvironmentVariables(text);
        // Normalize kernel/driver prefixes such as "\??\C:\..." or "\SystemRoot\..."
        if (expanded.StartsWith(@"\??\", StringComparison.Ordinal)) expanded = expanded[4..];
        else if (expanded.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            expanded = AppPaths.Windows + expanded[11..];

        foreach (var p in _paths)
        {
            int idx = expanded.IndexOf(p, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            int end = idx + p.Length;
            if (end == expanded.Length || expanded[end] is '\\' or '"' or ' ' or ',' or ';' or '|' or '\r' or '\n' or '<') return true;
        }
        return false;
    }

    // ── Protection ───────────────────────────────────────────────────────

    public static bool IsProtectedDirectory(string path)
    {
        string p;
        try { p = Path.GetFullPath(path).TrimEnd('\\'); } catch { return true; }
        if (p.Length <= 3) return true;
        if (ProtectedDirs.Value.Contains(p)) return true;
        if (p.StartsWith(AppPaths.Windows + "\\", StringComparison.OrdinalIgnoreCase) ||
            p.Equals(AppPaths.Windows, StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase)) return true;
        var parent = Path.GetDirectoryName(p);
        if (parent != null && ProtectedDirs.Value.Contains(parent) && ProtectedLeafNames.Contains(Path.GetFileName(p))) return true;
        if (parent != null && parent.Equals(Path.GetDirectoryName(AppPaths.UserProfile), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsProtectedKey(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return true;
        if (ProtectedKeyLeaves.Contains(parts[^1])) return true;
        int softIdx = Array.FindIndex(parts, s => s.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase));
        if (softIdx >= 0)
        {
            int depth = parts.Length - softIdx - 1;
            if (depth < 1) return true;
            if (depth == 1 && parts[^1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // ── Scan ─────────────────────────────────────────────────────────────

    public List<LeftoverItem> Run()
    {
        if (SettingsStore.IsExcluded(_t.Name))
            return new();

        Step("Looking in program folders", ScanFolders);
        Step("Checking shortcuts", ScanShortcuts);
        Step("Searching the registry", ScanSoftwareKeys);
        Step("Checking installer records", ScanInstallerRecords);
        Step("Checking store package data", ScanStorePackage);
        Step("Checking Microsoft Edge files", ScanEdge);
        if (_mode >= ScanMode.Moderate)
        {
            Step("Checking startup entries", ScanRunKeys);
            Step("Checking application paths", ScanAppPaths);
            Step("Checking services", ScanServices);
            Step("Checking scheduled tasks", ScanTasks);
            Step("Checking context menus", ScanContextMenus);
            Step("Checking environment PATH", ScanEnvironmentPath);
            Step("Checking browser native hosts", ScanBrowserNativeHosts);
        }
        if (_mode == ScanMode.Advanced)
        {
            Step("Checking COM registrations", ScanCom);
            Step("Checking file associations", ScanClasses);
            Step("Checking firewall rules", ScanFirewall);
            Step("Checking shell caches", ScanCaches);
            Step("Looking for loose files", ScanLooseFiles);
        }
        _status(L.T("Measuring results"));
        var result = Collapse();
        foreach (var item in result)
        {
            if (item.Kind == LeftoverKind.Folder) item.Size = ShellOps.DirectorySize(item.Path);
            else if (item.Kind == LeftoverKind.File) try { item.Size = new FileInfo(item.Path).Length; } catch { }
            item.OwnerProgram = _t.Name;
            item.IsChecked = item.Confidence == Confidence.High;
        }
        return result;
    }

    private void Step(string label, Action action)
    {
        _ct.ThrowIfCancellationRequested();
        _status(L.T(label));
        try { action(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppPaths.Log($"Scan step '{label}' failed: {ex.Message}"); }
    }

    private void AddItem(LeftoverKind kind, string path, string category, string reason, Confidence confidence, string? valueName = null)
    {
        if (SettingsStore.IsExcluded(path)) return;
        if (kind is LeftoverKind.Folder or LeftoverKind.File)
        {
            if (IsProtectedDirectory(path)) return;
            if (CollidesWithSiblingProgram(path, isPath: true)) return;
        }
        if (kind == LeftoverKind.RegistryKey && IsProtectedKey(path)) return;
        if (kind == LeftoverKind.RegistryKey && _otherUninstallKeys.Contains(path)) return;
        if (kind == LeftoverKind.Service && ProtectedServices.Contains(path)) return;

        var item = new LeftoverItem { Kind = kind, Path = path, ValueName = valueName, Category = category, Reason = reason, Confidence = confidence };
        if (_found.TryGetValue(item.Identity, out var existing) && existing.Confidence >= confidence) return;
        _found[item.Identity] = item;
    }

    private static IEnumerable<string> Dirs(string path) =>
        ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(path, "*",
            new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }));

    private static IEnumerable<string> Files(string path, string pattern = "*", bool recursive = false) =>
        ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(path, pattern,
            new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint }));

    private IEnumerable<string> FileRoots()
    {
        var roots = new List<string>
        {
            AppPaths.ProgramFiles, AppPaths.ProgramFilesX86, AppPaths.ProgramData, AppPaths.Roaming, AppPaths.Local,
            AppPaths.LocalLow, Path.Combine(AppPaths.Local, "Programs"), AppPaths.StartMenuPrograms, AppPaths.CommonStartMenuPrograms,
            Path.Combine(AppPaths.ProgramFiles, "Common Files"), Path.Combine(AppPaths.ProgramFilesX86, "Common Files"),
        };
        if (_mode == ScanMode.Advanced)
        {
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            roots.Add(AppPaths.UserProfile);
            roots.Add(AppPaths.Temp);
        }
        return roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private void ScanFolders()
    {
        foreach (var p in _paths.Where(Directory.Exists))
            AddItem(LeftoverKind.Folder, p, "Program folders", "Installation folder", Confidence.High);

        foreach (var root in FileRoots())
        {
            _ct.ThrowIfCancellationRequested();
            bool userRoot = root.Equals(AppPaths.UserProfile, StringComparison.OrdinalIgnoreCase);
            foreach (var dir in Dirs(root))
            {
                string leaf = Path.GetFileName(dir);
                if (userRoot && !leaf.StartsWith('.')) continue;

                string candidate = userRoot ? leaf.TrimStart('.') : leaf;
                var m = MatchName(candidate);
                if (m != Match.None)
                {
                    bool siblingConflict = CollidesWithSiblingProgram(candidate, isPath: false);
                    var conf = siblingConflict ? Confidence.Medium : (m == Match.Exact ? Confidence.High : Confidence.Medium);
                    string reason = siblingConflict
                        ? "Folder may be shared with another version of this program"
                        : m == Match.Exact ? "Folder named after the program" : "Folder with a similar name";
                    AddItem(LeftoverKind.Folder, dir, CategoryFor(root), reason, conf);
                    continue;
                }

                bool publisherDir = IsPublisher(leaf) ||
                                    (_mode == ScanMode.Advanced && _publisher is { Length: >= 4 } && Normalize(leaf).StartsWith(_publisher));
                if (!publisherDir) continue;

                var children = Dirs(dir).ToList();
                int matched = 0;
                foreach (var child in children)
                {
                    string childLeaf = Path.GetFileName(child);
                    var cm = DemoteRepeatedPublisher(MatchName(childLeaf, insidePublisher: true), childLeaf);
                    if (cm == Match.None) continue;
                    matched++;
                    bool siblingConflict = CollidesWithSiblingProgram(childLeaf, isPath: false);
                    var conf = siblingConflict ? Confidence.Medium : (cm == Match.Exact ? Confidence.High : Confidence.Medium);
                    AddItem(LeftoverKind.Folder, child, CategoryFor(root),
                        cm == Match.Exact ? "Program folder inside the publisher folder" : "Similar folder inside the publisher folder",
                        conf);
                }
                if (matched > 0 && matched == children.Count && !Files(dir).Any() && !IsProtectedDirectory(dir))
                    AddItem(LeftoverKind.Folder, dir, CategoryFor(root), "Publisher folder with nothing else in it", Confidence.Medium);
            }
        }
    }

    private static string CategoryFor(string root)
    {
        if (root.StartsWith(AppPaths.ProgramFiles, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(AppPaths.ProgramFilesX86, StringComparison.OrdinalIgnoreCase)) return "Program folders";
        if (root.Contains("Start Menu", StringComparison.OrdinalIgnoreCase)) return "Shortcuts";
        if (root.StartsWith(AppPaths.ProgramData, StringComparison.OrdinalIgnoreCase)) return "Shared application data";
        if (root.StartsWith(AppPaths.Temp, StringComparison.OrdinalIgnoreCase)) return "Temporary files";
        return "User application data";
    }

    private void ScanShortcuts()
    {
        var places = new List<(string Dir, bool Recursive)>
        {
            (AppPaths.StartMenuPrograms, true), (AppPaths.CommonStartMenuPrograms, true),
            (AppPaths.Desktop, false), (AppPaths.CommonDesktop, false),
            (AppPaths.Startup, false), (AppPaths.CommonStartup, false),
            (Path.Combine(AppPaths.Roaming, @"Microsoft\Internet Explorer\Quick Launch"), true),
        };
        foreach (var (dir, recursive) in places.Where(p => Directory.Exists(p.Dir)))
        {
            foreach (var lnk in Files(dir, "*.lnk", recursive))
            {
                _ct.ThrowIfCancellationRequested();
                string? target = ShellOps.ShortcutTarget(lnk);
                bool targetMissing = target != null && Path.IsPathRooted(target) && !File.Exists(target) && !Directory.Exists(target);
                if (target != null && RefersToInstall(target))
                {
                    AddItem(LeftoverKind.File, lnk, "Shortcuts", targetMissing ? "Broken shortcut to the program" : "Shortcut to the program", Confidence.High);
                }
                else if (target != null && targetMissing && _t.ExeNames.Contains(Path.GetFileName(target)))
                {
                    AddItem(LeftoverKind.File, lnk, "Shortcuts", "Broken shortcut to the program", Confidence.High);
                }
                else if (_mode >= ScanMode.Moderate && MatchName(Path.GetFileNameWithoutExtension(lnk)) == Match.Exact)
                {
                    AddItem(LeftoverKind.File, lnk, "Shortcuts", targetMissing ? "Broken shortcut with the program's name" : "Shortcut with the program's name",
                        targetMissing ? Confidence.High : Confidence.Medium);
                }
            }

            // Also scan Internet Shortcuts (.url) created by Steam, Epic Games, and web apps.
            foreach (var urlFile in Files(dir, "*.url", recursive))
            {
                _ct.ThrowIfCancellationRequested();
                var (url, iconFile) = ShellOps.UrlShortcutInfo(urlFile);
                bool iconRef = iconFile != null && RefersToInstall(iconFile);
                bool steamRef = _t.KeyName != null && _t.KeyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) &&
                                url != null && url.Contains(_t.KeyName["Steam App ".Length..], StringComparison.OrdinalIgnoreCase);
                if (iconRef || steamRef)
                    AddItem(LeftoverKind.File, urlFile, "Shortcuts", "Shortcut to the program", Confidence.High);
                else if (_mode >= ScanMode.Moderate && MatchName(Path.GetFileNameWithoutExtension(urlFile)) == Match.Exact)
                    AddItem(LeftoverKind.File, urlFile, "Shortcuts", "Shortcut with the program's name", Confidence.Medium);
            }
        }
    }

    private static readonly string[] SoftwareRoots =
    {
        @"HKEY_CURRENT_USER\Software", @"HKEY_LOCAL_MACHINE\SOFTWARE",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", @"HKEY_CURRENT_USER\Software\WOW6432Node",
    };

    private void ScanSoftwareKeys()
    {
        if (_t.UninstallKey != null && Reg.KeyExists(_t.UninstallKey))
            AddItem(LeftoverKind.RegistryKey, _t.UninstallKey, "Uninstall entries", "Program's uninstall entry", Confidence.High);

        foreach (var extra in _t.AdditionalUninstallKeys.Where(Reg.KeyExists))
            AddItem(LeftoverKind.RegistryKey, extra, "Uninstall entries", "Duplicate uninstall entry", Confidence.High);

        foreach (var root in SoftwareRoots)
        {
            _ct.ThrowIfCancellationRequested();
            foreach (var sub in Reg.SubKeys(root))
            {
                string path = root + "\\" + sub;
                var m = MatchName(sub);
                if (m != Match.None && !ProtectedKeyLeaves.Contains(sub))
                {
                    bool siblingConflict = CollidesWithSiblingProgram(sub, isPath: false);
                    var conf = siblingConflict ? Confidence.Medium : (m == Match.Exact ? Confidence.High : Confidence.Medium);
                    AddItem(LeftoverKind.RegistryKey, path, "Program settings",
                        siblingConflict ? "Key may be shared with another version of this program" :
                        m == Match.Exact ? "Settings key named after the program" : "Settings key with a similar name",
                        conf);
                    continue;
                }
                if (!IsPublisher(sub)) continue;

                var children = Reg.SubKeys(path);
                int matched = 0;
                foreach (var child in children)
                {
                    var cm = DemoteRepeatedPublisher(MatchName(child, insidePublisher: true), child);
                    if (cm == Match.None) continue;
                    matched++;
                    bool siblingConflict = CollidesWithSiblingProgram(child, isPath: false);
                    var conf = siblingConflict ? Confidence.Medium : (cm == Match.Exact ? Confidence.High : Confidence.Medium);
                    AddItem(LeftoverKind.RegistryKey, path + "\\" + child, "Program settings",
                        cm == Match.Exact ? "Program key inside the publisher key" : "Similar key inside the publisher key",
                        conf);
                }
                if (matched > 0 && matched == children.Length && !ProtectedKeyLeaves.Contains(sub))
                {
                    using var k = Reg.Open(path);
                    if (k != null && k.ValueCount == 0)
                        AddItem(LeftoverKind.RegistryKey, path, "Program settings", "Publisher key with nothing else in it", Confidence.Medium);
                }
            }
        }

        // Other uninstall entries that point into the same folder (bundled components, broken duplicates).
        if (_mode >= ScanMode.Moderate && _paths.Count > 0)
        {
            foreach (var root in ProgramInventory.UninstallRoots)
            foreach (var sub in Reg.SubKeys(root))
            {
                string path = root + "\\" + sub;
                if (path.Equals(_t.UninstallKey, StringComparison.OrdinalIgnoreCase)) continue;
                using var k = Reg.Open(path);
                if (k == null) continue;
                string? loc = Reg.GetString(k, "InstallLocation");
                string? un = Reg.GetString(k, "UninstallString");
                var exe = CommandLine.ExecutablePath(un);
                bool orphan = exe != null && Path.IsPathRooted(exe) && !File.Exists(exe);
                if ((RefersToInstall(loc) || RefersToInstall(un)) && orphan)
                    AddItem(LeftoverKind.RegistryKey, path, "Uninstall entries", "Orphaned uninstall entry in the same folder", Confidence.High);
            }
        }
    }

    public static string? PackGuid(string? code)
    {
        if (code == null || !Guid.TryParse(code, out var g)) return null;
        string s = g.ToString("N").ToUpperInvariant();
        static string Rev(string x) => new(x.Reverse().ToArray());
        var sb = new StringBuilder(32);
        sb.Append(Rev(s[..8])).Append(Rev(s[8..12])).Append(Rev(s[12..16]));
        for (int i = 16; i < 32; i += 2) sb.Append(s[i + 1]).Append(s[i]);
        return sb.ToString();
    }

    private void ScanInstallerRecords()
    {
        var packed = PackGuid(_t.ProductCode);
        if (packed != null)
        {
            string sid = WindowsIdentity.GetCurrent().User?.Value ?? "";
            var keys = new[]
            {
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\Products\" + packed,
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\Features\" + packed,
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\" + packed,
                $@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\{sid}\Products\{packed}",
                @"HKEY_CURRENT_USER\Software\Microsoft\Installer\Products\" + packed,
                @"HKEY_CURRENT_USER\Software\Microsoft\Installer\Features\" + packed,
            };
            foreach (var k in keys.Where(Reg.KeyExists))
                AddItem(LeftoverKind.RegistryKey, k, "Windows Installer", "Windows Installer product record", Confidence.High);
        }

        // WiX Burn cached installer package matching exact ProductCode or KeyName GUID.
        foreach (var guid in new[] { _t.ProductCode, _t.KeyName }.Where(g => g != null && g.StartsWith('{') && g.EndsWith('}')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string cacheDir = Path.Combine(AppPaths.ProgramData, "Package Cache", guid!);
            if (Directory.Exists(cacheDir))
                AddItem(LeftoverKind.Folder, cacheDir, "Shared application data", "Cached installer package", Confidence.High);
        }
    }

    private void ScanStorePackage()
    {
        if (_t.PackageFamilyName is not { Length: > 0 } pfn) return;
        var dir = Path.Combine(AppPaths.Local, "Packages", pfn);
        if (Directory.Exists(dir))
            AddItem(LeftoverKind.Folder, dir, "User application data", "Package data folder", Confidence.High);
        foreach (var key in new[]
                 {
                     @"HKEY_CURRENT_USER\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Storage\" + pfn.ToLowerInvariant(),
                     @"HKEY_CURRENT_USER\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\" + pfn,
                 })
        {
            if (Reg.KeyExists(key)) AddItem(LeftoverKind.RegistryKey, key, "Package registration", "App container data", Confidence.High);
        }
    }

    /// <summary>
    /// Edge keeps a second full copy of its binaries in EdgeCore that its uninstaller leaves behind.
    /// Offered for review only, and only while WebView2 has its own separate copy and nothing runs from it.
    /// </summary>
    private void ScanEdge()
    {
        if (!_names.Contains("edge") || _publisher != "microsoft") return;
        string root = Path.Combine(AppPaths.ProgramFilesX86, "Microsoft");
        string core = Path.Combine(root, "EdgeCore");
        if (!Directory.Exists(core) || File.Exists(Path.Combine(root, @"Edge\Application\msedge.exe"))) return;

        bool webViewHasOwnCopy = Dirs(Path.Combine(root, @"EdgeWebView\Application"))
            .Any(d => File.Exists(Path.Combine(d, "msedgewebview2.exe")));

        bool inUse = false;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!inUse && p.MainModule?.FileName.StartsWith(core, StringComparison.OrdinalIgnoreCase) == true)
                    inUse = true;
            }
            catch { }
            finally { p.Dispose(); }
        }
        if (webViewHasOwnCopy && !inUse)
            AddItem(LeftoverKind.Folder, core, "Program folders", "Edge core files (WebView2 keeps its own copy)", Confidence.Medium);
    }

    private static readonly string[] RunKeys =
    {
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
    };

    private void ScanRunKeys()
    {
        foreach (var runKey in RunKeys)
        {
            using var k = Reg.Open(runKey);
            if (k == null) continue;
            bool isRunOnce = runKey.EndsWith("RunOnce", StringComparison.OrdinalIgnoreCase);

            foreach (var name in k.GetValueNames())
            {
                string? data = Reg.GetString(k, name);
                var exe = CommandLine.ExecutablePath(data);
                bool missing = exe != null && Path.IsPathRooted(exe) && !File.Exists(exe);
                bool hit = RefersToInstall(data) ||
                           (missing && (MatchName(name) == Match.Exact || _t.ExeNames.Contains(Path.GetFileName(exe!))));
                if (!hit) continue;
                AddItem(LeftoverKind.RegistryValue, runKey, "Startup entries", missing ? "Startup entry pointing to a missing file" : "Starts the program at sign-in",
                    Confidence.High, name);

                // StartupApproved applies to Run / Run32 only, not RunOnce.
                if (!isRunOnce)
                {
                    string approved = runKey.Replace(@"CurrentVersion\Run", @"CurrentVersion\Explorer\StartupApproved\Run")
                                            .Replace(@"WOW6432Node\Microsoft", "Microsoft");
                    if (runKey.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase)) approved += "32";
                    if (Reg.ValueExists(approved, name))
                        AddItem(LeftoverKind.RegistryValue, approved, "Startup entries", "Startup approval record", Confidence.High, name);
                }
            }
        }
    }

    private void ScanAppPaths()
    {
        foreach (var root in new[]
                 {
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths",
                     @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\App Paths",
                 })
        {
            foreach (var sub in Reg.SubKeys(root))
            {
                using var k = Reg.Open(root + "\\" + sub);
                if (k == null) continue;
                string? target = Reg.GetString(k, "");
                string? path = Reg.GetString(k, "Path");
                bool missing = target != null && Path.IsPathRooted(target.Trim('"')) && !File.Exists(target.Trim('"'));
                if (RefersToInstall(target) || RefersToInstall(path) || (missing && _t.ExeNames.Contains(sub)))
                    AddItem(LeftoverKind.RegistryKey, root + "\\" + sub, "Application paths", "Registers the program's executable", Confidence.High);
            }
        }
    }

    private void ScanServices()
    {
        const string root = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services";
        foreach (var name in Reg.SubKeys(root))
        {
            if (ProtectedServices.Contains(name)) continue;
            string svcPath = root + "\\" + name;
            using var k = Reg.Open(svcPath);
            if (k == null) continue;
            string? image = Reg.GetString(k, "ImagePath");
            string? svcDll = Reg.GetString(svcPath + @"\Parameters", "ServiceDll");
            if (image == null && svcDll == null) continue;

            string? targetStr = RefersToInstall(svcDll) ? svcDll : image;
            if (targetStr == null) continue;

            string normalized = targetStr.StartsWith(@"\??\", StringComparison.Ordinal) ? targetStr[4..] : targetStr;
            var exe = CommandLine.ExecutablePath(normalized);
            bool missing = exe != null && Path.IsPathRooted(exe) && !File.Exists(exe);

            if (RefersToInstall(image) || RefersToInstall(svcDll))
                AddItem(LeftoverKind.Service, name, "Services", missing ? "Service whose program file is gone" : "Service installed by the program", Confidence.High);
            else if (missing && exe != null && _t.ExeNames.Contains(Path.GetFileName(exe)))
                AddItem(LeftoverKind.Service, name, "Services", "Service whose program file is gone", Confidence.Medium);
        }
    }

    private void ScanContextMenus()
    {
        if (_paths.Count == 0 && _names.Count == 0) return;

        var menuRoots = new[]
        {
            @"HKEY_CURRENT_USER\Software\Classes\*\shell",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\*\shell",
            @"HKEY_CURRENT_USER\Software\Classes\Directory\shell",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Directory\shell",
            @"HKEY_CURRENT_USER\Software\Classes\Directory\Background\shell",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Directory\Background\shell",
            @"HKEY_CURRENT_USER\Software\Classes\Folder\shell",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Folder\shell",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Drive\shell",
        };

        foreach (var root in menuRoots)
        {
            foreach (var sub in Reg.SubKeys(root))
            {
                _ct.ThrowIfCancellationRequested();
                string keyPath = root + "\\" + sub;
                string? cmd = Reg.GetString(keyPath + @"\command", "");
                string? icon = Reg.GetString(keyPath, "Icon");
                if (RefersToInstall(cmd) || RefersToInstall(icon))
                    AddItem(LeftoverKind.RegistryKey, keyPath, "Context menus", "Right-click menu entry for the program", Confidence.High);
            }
        }

        // Also check shellex\ContextMenuHandlers referencing a CLSID whose InprocServer32 points to the install folder.
        if (_paths.Count == 0) return;
        var handlerRoots = new[]
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\*\shellex\ContextMenuHandlers",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Directory\Background\shellex\ContextMenuHandlers",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Folder\shellex\ContextMenuHandlers",
            @"HKEY_CURRENT_USER\Software\Classes\*\shellex\ContextMenuHandlers",
            @"HKEY_CURRENT_USER\Software\Classes\Directory\shellex\ContextMenuHandlers",
        };

        foreach (var root in handlerRoots)
        {
            foreach (var sub in Reg.SubKeys(root))
            {
                _ct.ThrowIfCancellationRequested();
                string keyPath = root + "\\" + sub;
                string? clsid = Reg.GetString(keyPath, "");
                if (string.IsNullOrWhiteSpace(clsid)) continue;
                if (!clsid.StartsWith('{')) clsid = sub;
                if (!clsid.StartsWith('{')) continue;

                string? dll = Reg.GetString(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\" + clsid + @"\InprocServer32", "")
                              ?? Reg.GetString(@"HKEY_CURRENT_USER\Software\Classes\CLSID\" + clsid + @"\InprocServer32", "");
                if (RefersToInstall(dll))
                    AddItem(LeftoverKind.RegistryKey, keyPath, "Context menus", "Shell extension context menu handler", Confidence.High);
            }
        }
    }

    private void ScanEnvironmentPath()
    {
        if (_paths.Count == 0) return;
        foreach (var keyPath in new[]
                 {
                     @"HKEY_CURRENT_USER\Environment",
                     @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment",
                 })
        {
            using var k = Reg.Open(keyPath);
            if (k == null) continue;
            string? raw = Reg.GetRawString(k, "Path");
            if (string.IsNullOrWhiteSpace(raw)) continue;

            foreach (var segment in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = segment.Trim();
                if (trimmed.Length == 0) continue;
                if (RefersToInstall(trimmed))
                    AddItem(LeftoverKind.EnvPath, keyPath, "Environment PATH", "PATH entry pointing to the program", Confidence.High, trimmed);
            }
        }
    }

    private void ScanBrowserNativeHosts()
    {
        if (_paths.Count == 0) return;
        var hostRoots = new[]
        {
            @"HKEY_CURRENT_USER\Software\Google\Chrome\NativeMessagingHosts",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Google\Chrome\NativeMessagingHosts",
            @"HKEY_CURRENT_USER\Software\Microsoft\Edge\NativeMessagingHosts",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Edge\NativeMessagingHosts",
            @"HKEY_CURRENT_USER\Software\Mozilla\NativeMessagingHosts",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Mozilla\NativeMessagingHosts",
        };
        foreach (var root in hostRoots)
        {
            foreach (var sub in Reg.SubKeys(root))
            {
                string keyPath = root + "\\" + sub;
                string? manifest = Reg.GetString(keyPath, "");
                if (RefersToInstall(manifest))
                    AddItem(LeftoverKind.RegistryKey, keyPath, "Browser integration", "Browser native messaging host", Confidence.High);
            }
        }
    }

    private void ScanCom()
    {
        if (_paths.Count == 0) return;
        foreach (var root in new[]
                 {
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Classes\CLSID",
                     @"HKEY_CURRENT_USER\Software\Classes\CLSID",
                 })
        {
            using var clsids = Reg.Open(root);
            if (clsids == null) continue;
            foreach (var id in clsids.GetSubKeyNames())
            {
                _ct.ThrowIfCancellationRequested();
                try
                {
                    using var k = clsids.OpenSubKey(id);
                    if (k == null) continue;
                    foreach (var server in new[] { "InprocServer32", "LocalServer32" })
                    {
                        using var s = k.OpenSubKey(server);
                        if (s != null && RefersToInstall(Reg.GetString(s, "")))
                        {
                            AddItem(LeftoverKind.RegistryKey, root + "\\" + id, "COM registrations", "COM class served by the program", Confidence.High);
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\TypeLib", @"HKEY_CURRENT_USER\Software\Classes\TypeLib" })
        {
            foreach (var lib in Reg.SubKeys(root))
            {
                _ct.ThrowIfCancellationRequested();
                string libPath = root + "\\" + lib;
                bool hit = false;
                foreach (var ver in Reg.SubKeys(libPath))
                foreach (var lcid in Reg.SubKeys(libPath + "\\" + ver))
                foreach (var plat in Reg.SubKeys(libPath + "\\" + ver + "\\" + lcid))
                    hit |= RefersToInstall(Reg.GetString(libPath + "\\" + ver + "\\" + lcid + "\\" + plat, ""));
                if (hit) AddItem(LeftoverKind.RegistryKey, libPath, "COM registrations", "Type library from the program", Confidence.High);
            }
        }
    }

    private void ScanClasses()
    {
        foreach (var root in new[] { @"HKEY_CURRENT_USER\Software\Classes", @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes" })
        {
            using var classes = Reg.Open(root);
            if (classes == null) continue;
            foreach (var name in classes.GetSubKeyNames())
            {
                _ct.ThrowIfCancellationRequested();
                if (name.StartsWith('.') || name.Equals("CLSID", StringComparison.OrdinalIgnoreCase) ||
                    ProtectedKeyLeaves.Contains(name) || name.Equals("Applications", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var k = classes.OpenSubKey(name + @"\shell\open\command");
                    using var icon = classes.OpenSubKey(name + @"\DefaultIcon");
                    if ((k != null && RefersToInstall(Reg.GetString(k, ""))) || (icon != null && RefersToInstall(Reg.GetString(icon, ""))))
                        AddItem(LeftoverKind.RegistryKey, root + "\\" + name, "File types and protocols", "File type or protocol handled by the program", Confidence.Medium);
                }
                catch { }
            }

            string apps = root + @"\Applications";
            foreach (var exe in Reg.SubKeys(apps))
            {
                string? cmd = Reg.GetString(apps + "\\" + exe + @"\shell\open\command", "");
                if (_t.ExeNames.Contains(exe) || RefersToInstall(cmd))
                    AddItem(LeftoverKind.RegistryKey, apps + "\\" + exe, "File types and protocols", "\"Open with\" registration", Confidence.High);
            }
        }

        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\RegisteredApplications", @"HKEY_CURRENT_USER\Software\RegisteredApplications" })
        {
            using var k = Reg.Open(root);
            if (k == null) continue;
            foreach (var name in k.GetValueNames())
            {
                if (MatchName(name) != Match.Exact) continue;
                string? capsPath = Reg.GetString(k, name);
                if (capsPath == null) continue;
                string hive = root.StartsWith(Reg.HKLM) ? Reg.HKLM : Reg.HKCU;
                if (!Reg.KeyExists(hive + "\\" + capsPath))
                    AddItem(LeftoverKind.RegistryValue, root, "File types and protocols", "Registered application with missing capabilities", Confidence.High, name);
            }
        }
    }

    private static string ReadTaskXml(string file)
    {
        byte[] bytes = File.ReadAllBytes(file);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        // Heuristic: UTF-16 LE without BOM has zero high bytes in ASCII XML tags.
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0)
            return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private void ScanTasks()
    {
        string tasksDir = Path.Combine(Environment.SystemDirectory, "Tasks");
        if (!Directory.Exists(tasksDir)) return;
        foreach (var file in Files(tasksDir, "*", recursive: true))
        {
            _ct.ThrowIfCancellationRequested();
            string rel = file[tasksDir.Length..];
            // Protect core Windows OS tasks, but allow Microsoft product tasks (EdgeUpdate, Office, OneDrive) when uninstalling them.
            if (rel.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) && _publisher != "microsoft") continue;

            string text;
            try { text = ReadTaskXml(file); } catch { continue; }
            bool refers = RefersToInstall(text);
            if (refers || MatchName(Path.GetFileName(file)) == Match.Exact)
                AddItem(LeftoverKind.ScheduledTask, rel, "Scheduled tasks", "Scheduled task that runs the program",
                    refers ? Confidence.High : Confidence.Medium);
        }
    }

    private void ScanFirewall()
    {
        const string rules = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        using var k = Reg.Open(rules);
        if (k == null) return;
        foreach (var name in k.GetValueNames())
        {
            var data = Reg.GetString(k, name);
            if (data == null) continue;
            var app = Regex.Match(data, @"\|App=([^|]+)");
            if (app.Success && RefersToInstall(app.Groups[1].Value))
                AddItem(LeftoverKind.RegistryValue, rules, "Firewall rules", "Firewall rule for the program", Confidence.Medium, name);
        }
    }

    private void ScanCaches()
    {
        foreach (var (key, label) in new[]
                 {
                     (@"HKEY_CURRENT_USER\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", "Shell name cache"),
                     (@"HKEY_CURRENT_USER\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store", "Compatibility record"),
                     (@"HKEY_CURRENT_USER\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", "Compatibility setting"),
                     (@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", "Compatibility setting"),
                 })
        {
            using var k = Reg.Open(key);
            if (k == null) continue;
            foreach (var name in k.GetValueNames())
                if (RefersToInstall(name))
                    AddItem(LeftoverKind.RegistryValue, key, "Shell caches", label, Confidence.Low, name);
        }
    }

    private void ScanLooseFiles()
    {
        foreach (var root in new[] { AppPaths.ProgramData, AppPaths.Roaming, AppPaths.Local, AppPaths.Temp }.Where(Directory.Exists))
        foreach (var file in Files(root))
        {
            if (MatchName(Path.GetFileNameWithoutExtension(file)) == Match.Exact)
                AddItem(LeftoverKind.File, file, CategoryFor(root), "File named after the program", Confidence.Low);
        }
    }

    /// <summary>
    /// Drops items nested inside another reported folder or key, but only when that parent is at least as
    /// certain. A likely leftover inside an uncertain parent (a publisher folder) stays visible and selected.
    /// </summary>
    private List<LeftoverItem> Collapse()
    {
        var ordered = _found.Values.OrderBy(i => i.Path.Length).ToList();
        var folders = new List<LeftoverItem>();
        var keys = new List<LeftoverItem>();
        var result = new List<LeftoverItem>();
        foreach (var item in ordered)
        {
            switch (item.Kind)
            {
                case LeftoverKind.Folder or LeftoverKind.File:
                    if (folders.Any(f => f.Confidence >= item.Confidence &&
                                         item.Path.StartsWith(f.Path + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                    if (item.Kind == LeftoverKind.Folder) folders.Add(item);
                    break;
                case LeftoverKind.RegistryKey:
                    if (keys.Any(k => k.Confidence >= item.Confidence &&
                                      item.Path.StartsWith(k.Path + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                    keys.Add(item);
                    break;
                case LeftoverKind.RegistryValue:
                    if (keys.Any(k => k.Confidence >= item.Confidence &&
                                      (item.Path.Equals(k.Path, StringComparison.OrdinalIgnoreCase) ||
                                       item.Path.StartsWith(k.Path + "\\", StringComparison.OrdinalIgnoreCase)))) continue;
                    break;
            }
            result.Add(item);
        }
        return result.OrderByDescending(i => i.Confidence).ThenBy(i => i.Category).ThenBy(i => i.Path).ToList();
    }
}
