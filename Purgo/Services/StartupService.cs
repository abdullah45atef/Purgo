using Purgo.Core;
using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Purgo.Models;

namespace Purgo.Services;

/// <summary>Startup entries: Registry Run keys, Startup folders, and Logon/Boot Scheduled Tasks.</summary>
public static class StartupService
{
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    private static readonly (string RunKey, string ApprovedKey, string Label)[] RunSources =
    {
        (@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", Reg.HKCU + "\\" + Approved + "Run", "Registry · current user"),
        (@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", Reg.HKLM + "\\" + Approved + "Run", "Registry · all users"),
        (@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", Reg.HKLM + "\\" + Approved + "Run32", "Registry · all users (32-bit)"),
    };

    public static List<StartupItem> Load()
    {
        var list = new List<StartupItem>();
        foreach (var (runKey, approvedKey, label) in RunSources)
        {
            using var k = Reg.Open(runKey);
            if (k == null) continue;
            foreach (var name in k.GetValueNames())
            {
                string cmd = Reg.GetString(k, name) ?? "";
                if (cmd.Length == 0) continue;
                list.Add(Build(name, cmd, label, approvedKey, name, runKey: runKey, shortcut: null, taskPath: null,
                    target: CommandLine.ExecutablePath(cmd), enabledOverride: null));
            }
        }

        var folders = new[]
        {
            (AppPaths.Startup, Reg.HKCU + "\\" + Approved + "StartupFolder", "Startup folder · current user"),
            (AppPaths.CommonStartup, Reg.HKLM + "\\" + Approved + "StartupFolder", "Startup folder · all users"),
        };
        foreach (var (dir, approvedKey, label) in folders)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                string? target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellOps.ShortcutTarget(file) : file;
                list.Add(Build(Path.GetFileNameWithoutExtension(file), target ?? file, label, approvedKey, fileName,
                    runKey: null, shortcut: file, taskPath: null, target: target, enabledOverride: null));
            }
        }

        list.AddRange(LoadStartupTasks());

        return list.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static IEnumerable<StartupItem> LoadStartupTasks()
    {
        string tasksDir = Path.Combine(Environment.SystemDirectory, "Tasks");
        if (!Directory.Exists(tasksDir)) yield break;

        foreach (var file in ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(tasksDir, "*",
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })))
        {
            string rel = file[tasksDir.Length..];
            if (rel.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;

            StartupItem? item = null;
            try
            {
                string xmlText = ReadTaskText(file);
                var doc = XDocument.Parse(xmlText);
                var root = doc.Root;
                if (root == null) continue;

                // Only include tasks triggered at Logon or Boot.
                var triggers = root.Descendants().Where(x => x.Name.LocalName is "LogonTrigger" or "BootTrigger").ToList();
                if (triggers.Count == 0) continue;

                var exec = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "Exec");
                string? cmd = exec?.Elements().FirstOrDefault(x => x.Name.LocalName == "Command")?.Value;
                string? args = exec?.Elements().FirstOrDefault(x => x.Name.LocalName == "Arguments")?.Value;
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                string fullCmd = string.IsNullOrWhiteSpace(args) ? cmd : $"{cmd} {args}";
                string? enabledStr = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "Settings")?
                    .Elements().FirstOrDefault(x => x.Name.LocalName == "Enabled")?.Value;
                bool enabled = !string.Equals(enabledStr, "false", StringComparison.OrdinalIgnoreCase);

                string? target = CommandLine.ExecutablePath(cmd);
                item = Build(Path.GetFileName(file), fullCmd, "Scheduled task", "", "", runKey: null, shortcut: null,
                    taskPath: rel, target: target, enabledOverride: enabled);
            }
            catch { }
            if (item != null) yield return item;
        }
    }

    private static string ReadTaskText(string file)
    {
        byte[] bytes = File.ReadAllBytes(file);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0) return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static StartupItem Build(string name, string command, string location, string approvedKey, string approvedName,
        string? runKey, string? shortcut, string? taskPath, string? target, bool? enabledOverride)
    {
        string publisher = "";
        bool missing = false;
        if (target != null && Path.IsPathRooted(target))
        {
            if (File.Exists(target))
            {
                try { publisher = FileVersionInfo.GetVersionInfo(target).CompanyName?.Trim() ?? ""; } catch { }
            }
            else missing = true;
        }
        return new StartupItem
        {
            Name = name,
            Command = command,
            Location = location,
            RunKey = runKey,
            ShortcutPath = shortcut,
            TaskPath = taskPath,
            ApprovedKey = approvedKey,
            ApprovedName = approvedName,
            TargetPath = target,
            Publisher = publisher,
            TargetMissing = missing,
            Enabled = enabledOverride ?? IsEnabled(approvedKey, approvedName),
        };
    }

    private static bool IsEnabled(string approvedKey, string name)
    {
        if (string.IsNullOrEmpty(approvedKey)) return true;
        using var k = Reg.Open(approvedKey);
        return k?.GetValue(name) is not byte[] { Length: > 0 } b || b[0] % 2 == 0;
    }

    public static void SetEnabled(StartupItem item, bool enabled)
    {
        if (item.TaskPath != null)
        {
            string flag = enabled ? "/Enable" : "/Disable";
            var (code, _, err) = Proc.RunAsync("schtasks.exe", $"/Change /TN \"{item.TaskPath}\" {flag}", 15_000).GetAwaiter().GetResult();
            if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Could not update scheduled task." : err.Trim());
            item.Enabled = enabled;
            return;
        }

        var parts = item.ApprovedKey.Split('\\', 2);
        var hive = parts[0] == Reg.HKLM ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var k = root.CreateSubKey(parts[1], true);
        var data = new byte[12];
        data[0] = enabled ? (byte)2 : (byte)3;
        if (!enabled) BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(data, 4);
        k.SetValue(item.ApprovedName, data, RegistryValueKind.Binary);
        item.Enabled = enabled;
    }

    public static void Delete(StartupItem item)
    {
        var session = BackupService.Begin(L.F("Startup entry: {0}", item.Name));
        if (item.TaskPath != null)
        {
            string source = Path.Combine(Environment.SystemDirectory, "Tasks") + item.TaskPath;
            string xmlFile = "t001.xml";
            bool copied = false;
            if (File.Exists(source))
            {
                File.Copy(source, Path.Combine(session.Folder, xmlFile), true);
                copied = true;
            }
            var (code, _, err) = Proc.RunAsync("schtasks.exe", $"/Delete /TN \"{item.TaskPath}\" /F", 20_000).GetAwaiter().GetResult();
            if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Could not delete task." : err.Trim());
            session.Entries.Add(new BackupEntry { Kind = LeftoverKind.ScheduledTask, Path = item.TaskPath, File = copied ? xmlFile : null });
            BackupService.Save(session);
            return;
        }

        if (item.RunKey != null)
        {
            if (RegExport.ExportValue(item.RunKey, item.Name, Path.Combine(session.Folder, "r001.reg")))
                session.Entries.Add(new BackupEntry { Kind = LeftoverKind.RegistryValue, Path = item.RunKey, ValueName = item.Name, File = "r001.reg" });
            Reg.DeleteValue(item.RunKey, item.Name);
        }
        else if (item.ShortcutPath != null)
        {
            if (!ShellOps.Recycle(item.ShortcutPath)) File.Delete(item.ShortcutPath);
            session.Entries.Add(new BackupEntry { Kind = LeftoverKind.File, Path = item.ShortcutPath, Note = "Moved to the Recycle Bin" });
        }
        if (!string.IsNullOrEmpty(item.ApprovedKey) && Reg.ValueExists(item.ApprovedKey, item.ApprovedName))
            Reg.DeleteValue(item.ApprovedKey, item.ApprovedName);
        BackupService.Save(session);
    }
}
