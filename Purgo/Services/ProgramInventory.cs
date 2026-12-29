using Purgo.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Purgo.Models;

namespace Purgo.Services;

public static class ProgramInventory
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    private sealed record Source(RegistryHive Hive, string RootName, string Path, string Arch, bool PerUser);

    private static readonly Source[] Sources =
    {
        new(RegistryHive.LocalMachine, Reg.HKLM, UninstallPath, "64-bit", false),
        new(RegistryHive.LocalMachine, Reg.HKLM, UninstallPathWow, "32-bit", false),
        new(RegistryHive.CurrentUser, Reg.HKCU, UninstallPath, "", true),
        new(RegistryHive.CurrentUser, Reg.HKCU, UninstallPathWow, "32-bit", true),
    };

    public static IReadOnlyList<string> UninstallRoots { get; } = Sources.Select(s => s.RootName + "\\" + s.Path).ToArray();

    private static readonly Regex GuidRx = new(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.Compiled);
    private static readonly Regex KbRx = new(@"\bKB\d{6,}\b", RegexOptions.Compiled);

    public static List<InstalledProgram> Load(bool includeSystem, bool includeUpdates)
    {
        var result = new List<InstalledProgram>();
        var seen = new Dictionary<string, InstalledProgram>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in Sources)
        {
            using var baseKey = RegistryKey.OpenBaseKey(src.Hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(src.Path);
            if (key == null) continue;

            foreach (var name in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub == null) continue;
                    var p = Read(sub, src, name);
                    if (p == null) continue;
                    if (p.IsSystemComponent && !includeSystem) continue;
                    if (p.IsUpdate && !includeUpdates) continue;

                    string dedupeKey = $"{p.Name}|{p.Version}|{p.Publisher}";
                    if (seen.TryGetValue(dedupeKey, out var existing))
                    {
                        // Keep track of shadow/mirror uninstall keys so Purgo cleans all of them.
                        if (!existing.RegistryKey.Equals(p.RegistryKey, StringComparison.OrdinalIgnoreCase) &&
                            !existing.AdditionalRegistryKeys.Contains(p.RegistryKey, StringComparer.OrdinalIgnoreCase))
                        {
                            existing.AdditionalRegistryKeys.Add(p.RegistryKey);
                        }
                        continue;
                    }
                    seen[dedupeKey] = p;
                    result.Add(p);
                }
                catch { /* broken entry: skip */ }
            }
        }

        return result.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static InstalledProgram? ReadEntry(string keyPath)
    {
        using var key = Reg.Open(keyPath);
        if (key == null) return null;
        var src = Sources.FirstOrDefault(s => keyPath.StartsWith(s.RootName + "\\" + s.Path + "\\", StringComparison.OrdinalIgnoreCase))
                  ?? Sources[0];
        return Read(key, src, Reg.Leaf(keyPath));
    }

    private static InstalledProgram? Read(RegistryKey k, Source src, string keyName)
    {
        string? name = Reg.GetString(k, "DisplayName");
        if (string.IsNullOrWhiteSpace(name)) return null;

        string? uninstall = Reg.GetString(k, "UninstallString");
        string? quiet = Reg.GetString(k, "QuietUninstallString");
        bool msi = Reg.GetInt(k, "WindowsInstaller") == 1 ||
                   (uninstall?.Contains("msiexec", StringComparison.OrdinalIgnoreCase) ?? false);

        string? productCode = null;
        if (GuidRx.IsMatch(keyName) && GuidRx.Match(keyName).Value.Length == keyName.Length) productCode = keyName;
        else if (msi && uninstall != null && GuidRx.Match(uninstall) is { Success: true } m) productCode = m.Value;

        if (uninstall == null && quiet == null && !(msi && productCode != null)) return null;

        string? parent = Reg.GetString(k, "ParentKeyName");
        string? release = Reg.GetString(k, "ReleaseType");
        bool isUpdate = parent != null ||
                        release is "Update" or "Hotfix" or "Security Update" or "Service Pack" ||
                        KbRx.IsMatch(name);

        string? displayIcon = Reg.GetString(k, "DisplayIcon");
        string? location = CleanPath(Reg.GetString(k, "InstallLocation"));
        if (location == null || !Directory.Exists(location))
            location = GuessLocation(displayIcon, uninstall) ?? location;

        DateTime? date = null;
        string? rawDate = Reg.GetString(k, "InstallDate");
        if (rawDate != null && DateTime.TryParseExact(rawDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            date = d;
        date ??= Reg.LastWriteTime(k);

        string installer = DetectInstallerType(k, keyName, msi, uninstall);

        bool missing = false;
        if (!msi && uninstall != null && !installer.Equals("Steam", StringComparison.OrdinalIgnoreCase))
        {
            var exePath = CommandLine.ExecutablePath(uninstall);
            missing = exePath != null && Path.IsPathRooted(exePath) && !File.Exists(exePath);
        }

        string arch = src.Arch;
        if (arch.Length == 0 && location != null)
            arch = location.Contains("(x86)", StringComparison.OrdinalIgnoreCase) ? "32-bit" : "64-bit";

        ulong estKb = Reg.GetUInt(k, "EstimatedSize");
        long sizeBytes = estKb > (ulong)(long.MaxValue / 1024) ? 0 : (long)estKb * 1024L;

        return new InstalledProgram
        {
            Name = name.Trim(),
            Publisher = Reg.GetString(k, "Publisher") ?? "",
            Version = Reg.GetString(k, "DisplayVersion") ?? "",
            InstallDate = date,
            InstallLocation = location,
            UninstallString = uninstall,
            QuietUninstallString = quiet,
            ModifyPath = Reg.GetString(k, "ModifyPath"),
            DisplayIcon = displayIcon,
            RegistryKey = src.RootName + "\\" + src.Path + "\\" + keyName,
            KeyName = keyName,
            IsMsi = msi,
            ProductCode = productCode,
            Architecture = L.T(arch.Length == 0 ? "Unknown" : arch),
            IsPerUser = src.PerUser,
            IsSystemComponent = Reg.GetInt(k, "SystemComponent") == 1,
            IsUpdate = isUpdate,
            InstallerType = installer,
            HelpLink = Reg.GetString(k, "HelpLink"),
            WebSite = Reg.GetString(k, "URLInfoAbout"),
            Comments = Reg.GetString(k, "Comments"),
            UninstallerMissing = missing,
            SizeBytes = sizeBytes,
        };
    }

    private static string DetectInstallerType(RegistryKey k, string keyName, bool msi, string? uninstall)
    {
        if (keyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) ||
            (uninstall?.Contains("steam://uninstall/", StringComparison.OrdinalIgnoreCase) ?? false))
            return "Steam";

        if (k.GetValue("BundleProviderKey") != null || k.GetValue("BundleVersion") != null ||
            (uninstall?.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) ?? false))
            return "WiX Burn";

        if (msi) return "MSI";

        if (k.GetValue("Inno Setup: AppId") != null || k.GetValue("Inno Setup: Setup Version") != null)
            return "Inno Setup";

        if (uninstall != null)
        {
            if (uninstall.Contains("InstallShield Installation Information", StringComparison.OrdinalIgnoreCase))
                return "InstallShield";

            var exePath = CommandLine.ExecutablePath(uninstall);
            var exeName = Path.GetFileName(exePath ?? "");

            if (exeName.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) &&
                uninstall.Contains("--uninstall", StringComparison.OrdinalIgnoreCase))
                return "Squirrel";

            if (exeName.StartsWith("unins", StringComparison.OrdinalIgnoreCase) && exeName.Contains("000"))
                return "Inno Setup";

            // Verify NSIS/Inno/InstallShield from actual binary instead of guessing from "Uninstall.exe".
            if (exePath != null && Path.IsPathRooted(exePath) && File.Exists(exePath))
            {
                var sig = SniffExecutableInstaller(exePath);
                if (sig != null) return sig;
            }
        }
        return "EXE";
    }

    private static string? SniffExecutableInstaller(string exePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            string desc = $"{info.FileDescription} {info.ProductName} {info.InternalName} {info.Comments}";
            if (desc.Contains("Inno Setup", StringComparison.OrdinalIgnoreCase)) return "Inno Setup";
            if (desc.Contains("Nullsoft", StringComparison.OrdinalIgnoreCase) || desc.Contains("NSIS", StringComparison.OrdinalIgnoreCase)) return "NSIS";
            if (desc.Contains("InstallShield", StringComparison.OrdinalIgnoreCase)) return "InstallShield";

            // Fast binary check for NullsoftInst magic header (usually within the first 256 KB of NSIS stubs).
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int toRead = (int)Math.Min(fs.Length, 262_144);
            if (toRead <= 0) return null;
            byte[] buf = new byte[toRead];
            int n = fs.Read(buf, 0, toRead);
            ReadOnlySpan<byte> span = buf.AsSpan(0, n);
            if (span.IndexOf("NullsoftInst"u8) >= 0) return "NSIS";
            if (span.IndexOf("Inno Setup"u8) >= 0) return "Inno Setup";
        }
        catch { }
        return null;
    }

    public static string? CleanPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"').Trim());
        if (p.Length < 3 || !Path.IsPathRooted(p)) return null;
        try { p = Path.GetFullPath(p); } catch { return null; }
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }

    /// <summary>Derives an install folder from the icon or uninstaller location when InstallLocation is empty.</summary>
    private static string? GuessLocation(string? displayIcon, string? uninstall)
    {
        foreach (var candidate in new[] { IconPath(displayIcon), CommandLine.ExecutablePath(uninstall) })
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathRooted(candidate)) continue;
            string? dir = Path.GetDirectoryName(candidate);
            if (dir == null || !Directory.Exists(dir)) continue;
            if (dir.StartsWith(AppPaths.Windows, StringComparison.OrdinalIgnoreCase)) continue;
            if (dir.Contains("Package Cache", StringComparison.OrdinalIgnoreCase)) continue;
            if (dir.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase)) continue;
            if (dir.StartsWith(AppPaths.Temp, StringComparison.OrdinalIgnoreCase)) continue;
            if (LeftoverScanner.IsProtectedDirectory(dir)) continue;
            return dir.TrimEnd('\\');
        }
        return null;
    }

    public static string? IconPath(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        string p = displayIcon.Trim();
        int comma = p.LastIndexOf(',');
        if (comma > 2 && int.TryParse(p[(comma + 1)..].Trim(), out _)) p = p[..comma];
        return Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
    }
}
