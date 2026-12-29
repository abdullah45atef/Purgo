using Purgo.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using Purgo.Models;

namespace Purgo.Services;

public static class BackupService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static BackupSession Begin(string label)
    {
        string id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x1000, 0xFFFF):x4}";
        string folder = Path.Combine(AppPaths.Backups, id);
        Directory.CreateDirectory(folder);
        return new BackupSession { Id = id, Label = label, Created = DateTime.Now, Folder = folder };
    }

    public static void Save(BackupSession session)
    {
        if (session.Entries.Count == 0)
        {
            try { Directory.Delete(session.Folder, true); } catch { }
            return;
        }
        File.WriteAllText(Path.Combine(session.Folder, "manifest.json"), JsonSerializer.Serialize(session, Json));
    }

    public static List<BackupSession> List()
    {
        var list = new List<BackupSession>();
        foreach (var dir in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(AppPaths.Backups)))
        {
            try
            {
                var file = Path.Combine(dir, "manifest.json");
                if (!File.Exists(file)) continue;
                var s = JsonSerializer.Deserialize<BackupSession>(File.ReadAllText(file), Json);
                if (s == null) continue;
                s.Folder = dir;
                list.Add(s);
            }
            catch { }
        }
        return list.OrderByDescending(s => s.Created).ToList();
    }

    public static void Delete(BackupSession session)
    {
        if (Directory.Exists(session.Folder)) Directory.Delete(session.Folder, true);
    }

    public static async Task<(int Restored, int Failed, bool NeedsRestart)> RestoreAsync(BackupSession session)
    {
        int ok = 0, failed = 0;
        bool needsRestart = false;
        foreach (var e in session.Entries.Where(e => e.File != null))
        {
            string file = Path.Combine(session.Folder, e.File!);
            if (!File.Exists(file)) { failed++; continue; }

            if (e.Kind == LeftoverKind.FileBackup)
            {
                try
                {
                    string? parent = Path.GetDirectoryName(e.Path);
                    if (parent != null) Directory.CreateDirectory(parent);
                    File.Copy(file, e.Path, true);
                    ok++;
                }
                catch { failed++; }
                continue;
            }

            int code;
            if (e.Kind == LeftoverKind.ScheduledTask)
                (code, _, _) = await Proc.RunAsync("schtasks.exe", $"/Create /TN \"{e.Path}\" /XML \"{file}\" /F");
            else
            {
                (code, _, _) = await Proc.RunAsync("reg.exe", $"import \"{file}\"");
                if (code == 0 && e.Kind == LeftoverKind.Service) needsRestart = true;
            }
            if (code == 0) ok++; else failed++;
        }
        return (ok, failed, needsRestart);
    }
}

public static class HistoryService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static List<HistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(AppPaths.HistoryFile)) return new();
            return JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(AppPaths.HistoryFile), Json) ?? new();
        }
        catch { return new(); }
    }

    public static void Record(HistoryEntry entry)
    {
        try
        {
            var list = Load();
            list.Insert(0, entry);
            if (list.Count > 500) list = list.Take(500).ToList();
            File.WriteAllText(AppPaths.HistoryFile, JsonSerializer.Serialize(list, Json));
        }
        catch (Exception ex) { AppPaths.Log("History save failed: " + ex.Message); }
    }

    public static void Clear()
    {
        try { if (File.Exists(AppPaths.HistoryFile)) File.Delete(AppPaths.HistoryFile); }
        catch { }
    }
}

public static class RestorePoints
{
    public static async Task<string?> CreateAsync(string description)
    {
        string desc = description.Replace("'", "''");
        if (desc.Length > 60) desc = desc[..60];
        string script = $@"
$k='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
$old=(Get-ItemProperty $k -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
Set-ItemProperty $k -Name SystemRestorePointCreationFrequency -Value 0 -Type DWord -ErrorAction SilentlyContinue
try {{ Checkpoint-Computer -Description '{desc}' -RestorePointType APPLICATION_UNINSTALL -ErrorAction Stop; 'OK' }}
catch {{ 'ERR:' + $_.Exception.Message }}
finally {{
  if ($null -eq $old) {{ Remove-ItemProperty $k -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue }}
  else {{ Set-ItemProperty $k -Name SystemRestorePointCreationFrequency -Value $old -ErrorAction SilentlyContinue }}
}}";
        var (_, output, err) = await Proc.PowerShellAsync(script, 300_000);
        output = output.Trim();
        if (output.EndsWith("OK")) return null;
        string msg = output.Contains("ERR:") ? output[(output.IndexOf("ERR:") + 4)..].Trim() : err.Trim();
        return string.IsNullOrWhiteSpace(msg) ? "System Restore did not respond." : msg;
    }

    /// <summary>Removing a restore point is what actually releases the space of files deleted after it.</summary>
    public static string? Delete(RestorePointInfo point)
    {
        int rc = Native.NativeMethods.SRRemoveRestorePoint(point.Sequence);
        return rc == 0 ? null : new System.ComponentModel.Win32Exception(rc).Message;
    }

    public static async Task<List<RestorePointInfo>> ListAsync()
    {
        const string script =
            "Get-ComputerRestorePoint -ErrorAction SilentlyContinue | ForEach-Object { [pscustomobject]@{ " +
            "Seq=$_.SequenceNumber; Desc=$_.Description; Type=[int]$_.RestorePointType; " +
            "Time=([Management.ManagementDateTimeConverter]::ToDateTime($_.CreationTime)).ToString('o') } } | ConvertTo-Json -Compress";
        var (_, output, _) = await Proc.PowerShellAsync(script);
        var list = new List<RestorePointInfo>();
        if (string.IsNullOrWhiteSpace(output)) return list;
        try
        {
            using var doc = JsonDocument.Parse(output.Trim());
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new() { doc.RootElement };
            foreach (var e in items)
            {
                int type = e.GetProperty("Type").GetInt32();
                list.Add(new RestorePointInfo
                {
                    Sequence = e.GetProperty("Seq").GetInt32(),
                    Description = e.GetProperty("Desc").GetString() ?? "",
                    Created = DateTime.Parse(e.GetProperty("Time").GetString()!),
                    Type = L.T(type switch { 0 => "Install", 1 => "Uninstall", 10 => "Driver", 12 => "Settings", 13 => "Cancelled", _ => "System" }),
                });
            }
        }
        catch { }
        return list.OrderByDescending(r => r.Created).ToList();
    }
}
