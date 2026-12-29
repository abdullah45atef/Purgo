using Purgo.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Purgo.Models;

namespace Purgo.Services;

/// <summary>
/// Install tracing: records the file system and registry before and after a setup runs,
/// filters out background OS/browser noise, and keeps the difference so the program can be removed completely later.
/// </summary>
public static class TraceService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public sealed class Snapshot
    {
        public HashSet<string> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record DirRoot(string Path, int DirDepth, int FileDepth, string[] Skip);
    private sealed record KeyRoot(string Path, int Depth, bool Values, string[] Skip);

    // Noisy cache/temp directory names ignored at any depth so background browser/OS activity doesn't pollute traces.
    private static readonly HashSet<string> NoisyDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp", "Cache", "Cache2", "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache",
        "DawnCache", "D3DSCache", "CrashDumps", "WER", "Logs", "Log", "Service Worker",
        "IndexedDB", "Session Storage", "Local Storage", "Network", "blob_storage", "Safe Browsing"
    };

    private static readonly string[] NoisyFileExts = { ".tmp", ".log", ".etl", ".ldb", ".lock", ".journal", ".wal", ".shm" };

    private static IEnumerable<DirRoot> DirRoots()
    {
        var none = Array.Empty<string>();
        yield return new(AppPaths.ProgramFiles, 3, 2, new[] { "WindowsApps", "Windows Defender", "ModifiableWindowsApps" });
        yield return new(AppPaths.ProgramFilesX86, 3, 2, new[] { "Windows Defender" });
        yield return new(AppPaths.ProgramData, 3, 2, new[] { "Package Cache", "Purgo", "regid.1991-06.com.microsoft", "USOShared", "USOPrivate" });
        yield return new(AppPaths.Roaming, 3, 2, new[] { "Identities" });
        yield return new(AppPaths.Local, 3, 2, new[] { "Temp", "Packages", "D3DSCache", "CrashDumps", "Comms", "ConnectedDevicesPlatform", "ElevatedDiagnostics" });
        yield return new(Path.Combine(AppPaths.Local, "Programs"), 3, 2, none);
        yield return new(AppPaths.LocalLow, 2, 1, none);
        yield return new(AppPaths.StartMenuPrograms, 3, 3, none);
        yield return new(AppPaths.CommonStartMenuPrograms, 3, 3, none);
        yield return new(AppPaths.Desktop, 1, 1, none);
        yield return new(AppPaths.CommonDesktop, 1, 1, none);
        yield return new(Path.Combine(Environment.SystemDirectory, "Tasks"), 2, 2, new[] { "Microsoft" });
    }

    private static IEnumerable<KeyRoot> KeyRoots()
    {
        var none = Array.Empty<string>();
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE", 3, false, new[] { "Classes", "WOW6432Node", "Policies" });
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", 3, false, new[] { "Classes", "Policies" });
        yield return new(@"HKEY_CURRENT_USER\Software", 3, false, new[] { "Classes", "Policies", "WOW6432Node" });
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes", 1, false, new[] { "Local Settings" });
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID", 1, false, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Classes\CLSID", 1, false, none);
        yield return new(@"HKEY_CURRENT_USER\Software\Classes", 1, false, new[] { "Local Settings" });
        yield return new(@"HKEY_CURRENT_USER\Software\Classes\CLSID", 1, false, none);
        foreach (var u in ProgramInventory.UninstallRoots) yield return new(u, 1, false, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", 1, false, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths", 1, false, none);
        yield return new(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", 0, true, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", 0, true, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", 0, true, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SOFTWARE\RegisteredApplications", 0, true, none);
        yield return new(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services", 1, false, none);
    }

    public static Snapshot Take(Action<string> status, CancellationToken ct)
    {
        var snap = new Snapshot();
        foreach (var root in DirRoots().Where(r => Directory.Exists(r.Path)))
        {
            ct.ThrowIfCancellationRequested();
            status(L.F("Recording {0}", root.Path));
            WalkDir(root.Path, 1, root, snap.Entries, ct);
        }
        foreach (var root in KeyRoots())
        {
            ct.ThrowIfCancellationRequested();
            status(L.F("Recording {0}", Reg.Short(root.Path)));
            using var key = Reg.Open(root.Path);
            if (key != null) WalkKey(key, root.Path, 1, root, snap.Entries);
        }
        return snap;
    }

    private static void WalkDir(string dir, int level, DirRoot root, HashSet<string> set, CancellationToken ct)
    {
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        if (level <= root.FileDepth)
        {
            foreach (var f in ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(dir, "*", opts)))
            {
                if (IsNoisyFile(f)) continue;
                set.Add("F\t" + f);
            }
        }
        if (level > root.DirDepth) return;
        foreach (var d in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(dir, "*", opts)))
        {
            ct.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(d);
            if (level == 1 && root.Skip.Contains(leaf, StringComparer.OrdinalIgnoreCase)) continue;
            if (NoisyDirNames.Contains(leaf)) continue;
            // Skip Windows OS internals under Microsoft\Windows while still allowing Microsoft\VS Code, Edge, etc.
            if (level == 2 && leaf.Equals("Windows", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(dir).Equals("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
            set.Add("D\t" + d);
            if (level < root.DirDepth || level < root.FileDepth) WalkDir(d, level + 1, root, set, ct);
        }
    }

    private static bool IsNoisyFile(string path)
    {
        string ext = Path.GetExtension(path);
        return NoisyFileExts.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    private static void WalkKey(RegistryKey key, string path, int level, KeyRoot root, HashSet<string> set)
    {
        if (root.Values && level == 1)
            foreach (var v in key.GetValueNames()) set.Add("V\t" + path + "\t" + v);
        if (level > root.Depth) return;
        string[] subs;
        try { subs = key.GetSubKeyNames(); } catch { return; }
        foreach (var sub in subs)
        {
            if (level == 1 && root.Skip.Contains(sub, StringComparer.OrdinalIgnoreCase)) continue;
            if (level == 2 && (sub.Equals("Windows", StringComparison.OrdinalIgnoreCase) || sub.Equals("Windows NT", StringComparison.OrdinalIgnoreCase)) &&
                Reg.Leaf(path).Equals("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
            string p = path + "\\" + sub;
            set.Add("K\t" + p);
            if (level >= root.Depth) continue;
            try
            {
                using var child = key.OpenSubKey(sub);
                if (child != null) WalkKey(child, p, level + 1, root, set);
            }
            catch { }
        }
    }

    public static TraceRecord Diff(string name, Snapshot before, Snapshot after)
    {
        var added = after.Entries.Where(e => !before.Entries.Contains(e))
            .Where(e => !e.Contains(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Length).ToList();

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var record = new TraceRecord { Id = Guid.NewGuid().ToString("N")[..12], Name = name, Created = DateTime.Now };
        string tasksDir = Path.Combine(Environment.SystemDirectory, "Tasks");
        const string services = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\";

        static bool Under(string path, HashSet<string> parents)
        {
            for (int i = path.LastIndexOf('\\'); i > 0; i = path.LastIndexOf('\\', i - 1))
                if (parents.Contains(path[..i])) return true;
            return false;
        }

        foreach (var entry in added)
        {
            var parts = entry.Split('\t');
            string kind = parts[0], path = parts[1];
            switch (kind)
            {
                case "D":
                    if (LeftoverScanner.IsProtectedDirectory(path) || Under(path, dirs)) continue;
                    dirs.Add(path);
                    record.Items.Add(new TraceItem { Kind = LeftoverKind.Folder, Path = path });
                    break;
                case "F":
                    if (LeftoverScanner.IsProtectedDirectory(path) || Under(path, dirs)) continue;
                    if (path.StartsWith(tasksDir + "\\", StringComparison.OrdinalIgnoreCase))
                        record.Items.Add(new TraceItem { Kind = LeftoverKind.ScheduledTask, Path = path[tasksDir.Length..] });
                    else
                        record.Items.Add(new TraceItem { Kind = LeftoverKind.File, Path = path });
                    break;
                case "K":
                    if (LeftoverScanner.IsProtectedKey(path) || Under(path, keys)) continue;
                    keys.Add(path);
                    if (path.StartsWith(services, StringComparison.OrdinalIgnoreCase))
                        record.Items.Add(new TraceItem { Kind = LeftoverKind.Service, Path = path[services.Length..] });
                    else
                        record.Items.Add(new TraceItem { Kind = LeftoverKind.RegistryKey, Path = path });
                    if (record.UninstallKey == null && ProgramInventory.UninstallRoots.Any(r => Reg.Leaf(path) != "" &&
                            path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)))
                    {
                        string? display = Reg.GetString(path, "DisplayName");
                        if (display != null) { record.UninstallKey = path; record.ProgramName = display; }
                    }
                    break;
                case "V":
                    if (keys.Contains(path) || Under(path, keys)) continue;
                    record.Items.Add(new TraceItem { Kind = LeftoverKind.RegistryValue, Path = path, ValueName = parts[2] });
                    break;
            }
        }
        return record;
    }

    public static void Save(TraceRecord record) =>
        File.WriteAllText(Path.Combine(AppPaths.Traces, record.Id + ".json"), JsonSerializer.Serialize(record, Json));

    public static List<TraceRecord> List()
    {
        var list = new List<TraceRecord>();
        foreach (var f in ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(AppPaths.Traces, "*.json")))
        {
            try
            {
                var r = JsonSerializer.Deserialize<TraceRecord>(File.ReadAllText(f), Json);
                if (r != null) list.Add(r);
            }
            catch { }
        }
        return list.OrderByDescending(r => r.Created).ToList();
    }

    public static void Delete(TraceRecord record)
    {
        var f = Path.Combine(AppPaths.Traces, record.Id + ".json");
        if (File.Exists(f)) File.Delete(f);
    }

    public static bool Exists(TraceItem item) => item.Kind switch
    {
        LeftoverKind.Folder => Directory.Exists(item.Path),
        LeftoverKind.File => File.Exists(item.Path),
        LeftoverKind.RegistryKey => Reg.KeyExists(item.Path),
        LeftoverKind.RegistryValue => Reg.ValueExists(item.Path, item.ValueName ?? ""),
        LeftoverKind.Service => Reg.KeyExists(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + item.Path),
        LeftoverKind.ScheduledTask => File.Exists(Path.Combine(Environment.SystemDirectory, "Tasks") + item.Path),
        _ => false
    };
}
