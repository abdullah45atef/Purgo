using Microsoft.Win32;
using Purgo.Core;
using Purgo.Models;

namespace Purgo.Services;

public sealed class RemovalReport
{
    public int Deleted { get; set; }
    public int Failed { get; set; }
    public int ScheduledOnReboot { get; set; }
    public long FreedBytes { get; set; }
    public List<string> Errors { get; } = new();
    public string? BackupId { get; set; }
}

/// <summary>Deletes leftovers. Registry data, PATH edits, and scheduled tasks are backed up first so they can be restored.</summary>
public static class LeftoverRemover
{
    public static async Task<RemovalReport> RemoveAsync(IReadOnlyList<LeftoverItem> items, string label, bool recycle, Action<string> progress)
    {
        var report = new RemovalReport();
        var session = BackupService.Begin(label);
        int n = 0;

        // Stop services and tasks first, then PATH/registry values before keys, then files, then deepest folders first.
        var ordered = items
            .OrderBy(i => i.Kind switch
            {
                LeftoverKind.Service => 0,
                LeftoverKind.ScheduledTask => 1,
                LeftoverKind.EnvPath => 2,
                LeftoverKind.RegistryValue => 3,
                LeftoverKind.RegistryKey => 4,
                LeftoverKind.File => 5,
                _ => 6
            })
            .ThenByDescending(i => i.Kind == LeftoverKind.Folder ? i.Path.Length : 0)
            .ToList();

        // Group EnvPath edits per registry key so we back up PATH once and remove all matching segments cleanly.
        var backedUpPathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ordered)
        {
            progress(L.F("Removing {0}", item.DisplayPath));
            try
            {
                switch (item.Kind)
                {
                    case LeftoverKind.EnvPath:
                    {
                        using var k = Reg.Open(item.Path, writable: true);
                        if (k == null) { report.Deleted++; break; }
                        string? raw = Reg.GetRawString(k, "Path");
                        if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(item.ValueName)) { report.Deleted++; break; }

                        if (backedUpPathKeys.Add(item.Path))
                        {
                            string file = $"r{++n:000}.reg";
                            if (RegExport.ExportValue(item.Path, "Path", Path.Combine(session.Folder, file)))
                                session.Entries.Add(new BackupEntry { Kind = LeftoverKind.EnvPath, Path = item.Path, ValueName = "Path", File = file, Note = "PATH backup" });
                        }

                        var kind = k.GetValueKind("Path");
                        var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries)
                            .Where(p => !p.Trim().TrimEnd('\\').Equals(item.ValueName.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        k.SetValue("Path", string.Join(";", parts), kind);
                        report.Deleted++;
                        break;
                    }
                    case LeftoverKind.RegistryValue:
                    {
                        if (!Reg.ValueExists(item.Path, item.ValueName ?? "")) { report.Deleted++; break; }
                        string file = $"r{++n:000}.reg";
                        if (RegExport.ExportValue(item.Path, item.ValueName ?? "", Path.Combine(session.Folder, file)))
                            session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, ValueName = item.ValueName, File = file });
                        Reg.DeleteValue(item.Path, item.ValueName ?? "");
                        report.Deleted++;
                        break;
                    }
                    case LeftoverKind.RegistryKey:
                    {
                        if (!Reg.KeyExists(item.Path)) { report.Deleted++; break; }
                        string file = $"r{++n:000}.reg";
                        RegExport.ExportKey(item.Path, Path.Combine(session.Folder, file));
                        Reg.DeleteKey(item.Path);
                        session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, File = file });
                        report.Deleted++;
                        break;
                    }
                    case LeftoverKind.Service:
                    {
                        string key = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + item.Path;
                        string file = $"s{++n:000}.reg";
                        bool backedUp = false;
                        if (Reg.KeyExists(key))
                        {
                            RegExport.ExportKey(key, Path.Combine(session.Folder, file));
                            backedUp = true;
                        }
                        // Wait until service actually stops so subsequent file deletion doesn't hit locked binaries.
                        await ProcessUnlocker.StopServiceAndWaitAsync(item.Path, 10_000);
                        var (code, _, _) = await Proc.RunAsync("sc.exe", $"delete \"{item.Path}\"", 30_000);
                        if (code != 0 && Reg.KeyExists(key)) Reg.DeleteKey(key);
                        if (backedUp)
                            session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = key, File = file, Note = "Service " + item.Path });
                        report.Deleted++;
                        break;
                    }
                    case LeftoverKind.ScheduledTask:
                    {
                        string source = Path.Combine(Environment.SystemDirectory, "Tasks") + item.Path;
                        string file = $"t{++n:000}.xml";
                        bool copied = false;
                        if (File.Exists(source))
                        {
                            File.Copy(source, Path.Combine(session.Folder, file), true);
                            copied = true;
                        }
                        var (code, _, err) = await Proc.RunAsync("schtasks.exe", $"/Delete /TN \"{item.Path}\" /F", 30_000);
                        if (code != 0)
                        {
                            if (!File.Exists(source)) { report.Deleted++; break; }
                            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Could not delete task." : err.Trim());
                        }
                        session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, File = copied ? file : null });
                        report.Deleted++;
                        break;
                    }
                    case LeftoverKind.File or LeftoverKind.Folder:
                    {
                        if (!File.Exists(item.Path) && !Directory.Exists(item.Path)) { report.Deleted++; break; }
                        if (LeftoverScanner.IsProtectedDirectory(item.Path)) throw new InvalidOperationException(L.T("Protected location"));
                        long size = item.Size;

                        if (recycle && ShellOps.Recycle(item.Path))
                        {
                            session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, Note = "Moved to the Recycle Bin" });
                            report.Deleted++;
                            report.FreedBytes += size;
                            break;
                        }

                        var (deleted, scheduled) = ShellOps.DeletePermanently(item.Path);
                        if (deleted)
                        {
                            session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, Note = "Deleted" });
                            report.Deleted++;
                            report.FreedBytes += size;
                        }
                        else if (scheduled)
                        {
                            session.Entries.Add(new BackupEntry { Kind = item.Kind, Path = item.Path, Note = "Removal at restart" });
                            report.ScheduledOnReboot++;
                        }
                        else
                        {
                            throw new IOException(L.T("Access denied or in use"));
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Errors.Add($"{item.DisplayPath}: {ex.Message}");
                AppPaths.Log($"Remove failed: {item.DisplayPath}: {ex.Message}");
            }
        }

        BackupService.Save(session);
        if (session.Entries.Count > 0) report.BackupId = session.Id;
        return report;
    }
}
