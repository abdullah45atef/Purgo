using Purgo.Core;
using Purgo.Models;

namespace Purgo.Services;

/// <summary>
/// Scans the whole system for orphaned leftovers from programs that were removed in the past:
/// broken uninstall entries, dead shortcuts, missing App Paths, dead Run entries, and dead services.
/// </summary>
public static class OrphanScanner
{
    public static List<LeftoverItem> Scan(Action<string> status, CancellationToken ct)
    {
        var found = new Dictionary<string, LeftoverItem>(StringComparer.OrdinalIgnoreCase);

        void Add(LeftoverKind kind, string path, string category, string reason, Confidence confidence, string? valueName = null)
        {
            if (SettingsStore.IsExcluded(path)) return;
            if (kind is LeftoverKind.File or LeftoverKind.Folder && LeftoverScanner.IsProtectedDirectory(path)) return;
            if (kind == LeftoverKind.RegistryKey && LeftoverScanner.IsProtectedKey(path)) return;
            var item = new LeftoverItem
            {
                Kind = kind,
                Path = path,
                ValueName = valueName,
                Category = category,
                Reason = reason,
                Confidence = confidence,
                IsChecked = confidence == Confidence.High,
            };
            found.TryAdd(item.Identity, item);
        }

        // 1. Broken Uninstall entries (uninstaller missing AND install folder gone).
        status(L.T("Checking broken uninstall entries"));
        foreach (var root in ProgramInventory.UninstallRoots)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var sub in Reg.SubKeys(root))
            {
                string keyPath = root + "\\" + sub;
                using var k = Reg.Open(keyPath);
                if (k == null) continue;
                if (Reg.GetInt(k, "SystemComponent") == 1) continue;
                if (Reg.GetInt(k, "WindowsInstaller") == 1) continue;
                string? un = Reg.GetString(k, "UninstallString");
                if (string.IsNullOrWhiteSpace(un) || un.Contains("msiexec", StringComparison.OrdinalIgnoreCase) ||
                    un.Contains("steam://", StringComparison.OrdinalIgnoreCase)) continue;
                var exe = CommandLine.ExecutablePath(un);
                if (exe == null || !Path.IsPathRooted(exe) || File.Exists(exe)) continue;

                string? loc = ProgramInventory.CleanPath(Reg.GetString(k, "InstallLocation"));
                bool folderGone = string.IsNullOrEmpty(loc) || !Directory.Exists(loc);
                Add(LeftoverKind.RegistryKey, keyPath, "Uninstall entries",
                    folderGone ? "Orphaned uninstall entry (program and uninstaller missing)" : "Uninstaller file is missing",
                    folderGone ? Confidence.High : Confidence.Medium);
            }
        }

        // 2. Broken Start Menu / Desktop shortcuts pointing to non-existent local paths.
        status(L.T("Checking broken shortcuts"));
        var places = new[]
        {
            (AppPaths.StartMenuPrograms, true),
            (AppPaths.CommonStartMenuPrograms, true),
            (AppPaths.Desktop, false),
            (AppPaths.CommonDesktop, false),
            (AppPaths.Startup, false),
            (AppPaths.CommonStartup, false),
        };
        foreach (var (dir, recursive) in places.Where(p => Directory.Exists(p.Item1)))
        {
            ct.ThrowIfCancellationRequested();
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var lnk in ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(dir, "*.lnk", opts)))
            {
                ct.ThrowIfCancellationRequested();
                string? target = ShellOps.ShortcutTarget(lnk);
                if (string.IsNullOrWhiteSpace(target) || !Path.IsPathRooted(target)) continue;
                // Only flag local fixed drives (ignore disconnected network/USB drives).
                try
                {
                    var root = Path.GetPathRoot(target);
                    if (root == null || new DriveInfo(root).DriveType != DriveType.Fixed) continue;
                }
                catch { continue; }

                if (!File.Exists(target) && !Directory.Exists(target))
                {
                    var item = new LeftoverItem
                    {
                        Kind = LeftoverKind.File,
                        Path = lnk,
                        Category = "Shortcuts",
                        Reason = "Shortcut pointing to a missing file",
                        Confidence = Confidence.High,
                        IsChecked = true,
                    };
                    try { item.Size = new FileInfo(lnk).Length; } catch { }
                    if (!SettingsStore.IsExcluded(lnk)) found.TryAdd(item.Identity, item);
                }
            }
        }

        // 3. Orphaned App Paths pointing to missing EXEs.
        status(L.T("Checking application paths"));
        foreach (var root in new[]
                 {
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths",
                     @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\App Paths",
                 })
        {
            ct.ThrowIfCancellationRequested();
            foreach (var sub in Reg.SubKeys(root))
            {
                string keyPath = root + "\\" + sub;
                string? target = Reg.GetString(keyPath, "");
                if (string.IsNullOrWhiteSpace(target)) continue;
                string exe = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
                if (!Path.IsPathRooted(exe)) continue;
                if (exe.StartsWith(AppPaths.Windows, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(exe))
                    Add(LeftoverKind.RegistryKey, keyPath, "Application paths", "Application path pointing to a missing executable", Confidence.High);
            }
        }

        // 4. Orphaned Startup Run entries pointing to missing EXEs.
        status(L.T("Checking startup entries"));
        foreach (var runKey in new[]
                 {
                     @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                 })
        {
            ct.ThrowIfCancellationRequested();
            using var k = Reg.Open(runKey);
            if (k == null) continue;
            foreach (var name in k.GetValueNames())
            {
                string? data = Reg.GetString(k, name);
                var exe = CommandLine.ExecutablePath(data);
                if (exe == null || !Path.IsPathRooted(exe)) continue;
                if (exe.StartsWith(AppPaths.Windows, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(exe))
                    Add(LeftoverKind.RegistryValue, runKey, "Startup entries", "Startup entry pointing to a missing file", Confidence.High, name);
            }
        }

        // 5. Dead PATH segments pointing to deleted non-Windows folders.
        status(L.T("Checking environment PATH"));
        foreach (var keyPath in new[]
                 {
                     @"HKEY_CURRENT_USER\Environment",
                     @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment",
                 })
        {
            ct.ThrowIfCancellationRequested();
            using var k = Reg.Open(keyPath);
            if (k == null) continue;
            string? raw = Reg.GetRawString(k, "Path");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var seg in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = seg.Trim();
                string expanded = Environment.ExpandEnvironmentVariables(trimmed);
                if (!Path.IsPathRooted(expanded)) continue;
                if (expanded.StartsWith(AppPaths.Windows, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var drv = Path.GetPathRoot(expanded);
                    if (drv == null || new DriveInfo(drv).DriveType != DriveType.Fixed) continue;
                }
                catch { continue; }
                if (!Directory.Exists(expanded))
                    Add(LeftoverKind.EnvPath, keyPath, "Environment PATH", "PATH entry pointing to a missing folder", Confidence.Medium, trimmed);
            }
        }

        return found.Values
            .OrderByDescending(i => i.Confidence)
            .ThenBy(i => i.Category)
            .ThenBy(i => i.Path)
            .ToList();
    }
}
