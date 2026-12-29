using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Purgo.Core;
using Purgo.Native;

namespace Purgo.Services;

public sealed record LockingProcess(int Pid, string Name, string? ImagePath, bool IsService, string? ServiceName);

/// <summary>
/// Finds running processes belonging to a program or locking its files (via Windows Restart Manager),
/// closes them cleanly when requested, and handles taking ownership of ACL-protected files/registry keys.
/// </summary>
public static class ProcessUnlocker
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm",
        "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw", "RuntimeBroker", "SearchHost",
        "StartMenuExperienceHost", "ShellExperienceHost", "ctfmon", "conhost", "audiodg", "spoolsv",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SearchIndexer", "TiWorker", "TrustedInstaller",
        "WmiPrvSE", "dllhost", "rundll32", "msiexec", "Purgo"
    };

    private static bool IsSafeToClose(int pid, string name)
    {
        if (pid <= 4 || pid == Environment.ProcessId) return false;
        string stem = Path.GetFileNameWithoutExtension(name);
        return !ProtectedProcesses.Contains(stem);
    }

    /// <summary>Finds running processes whose executable lives inside the target's install folders or matches its exe names.</summary>
    public static List<LockingProcess> FindRunningForTarget(ScanTarget target)
    {
        var result = new Dictionary<int, LockingProcess>();
        var currentPid = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4 || p.Id == currentPid) continue;
                string name = p.ProcessName;
                if (!IsSafeToClose(p.Id, name)) continue;
                string? path = Proc.ImagePath((uint)p.Id);
                bool match = false;
                if (path != null)
                {
                    foreach (var dir in target.InstallPaths)
                    {
                        if (path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                            break;
                        }
                    }
                    if (!match && target.ExeNames.Count > 0 && target.ExeNames.Contains(Path.GetFileName(path)))
                        match = true;
                }
                if (match)
                    result[p.Id] = new LockingProcess(p.Id, Path.GetFileName(path ?? name), path, false, null);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return result.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Uses Windows Restart Manager to find processes holding open handles to any of the given files/folders.</summary>
    public static List<LockingProcess> FindLockingProcesses(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                files.Add(path);
            }
            else if (Directory.Exists(path))
            {
                try
                {
                    var opts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    };
                    foreach (var f in Directory.EnumerateFiles(path, "*", opts))
                    {
                        files.Add(f);
                        if (files.Count >= 200) break;
                    }
                }
                catch { }
            }
            if (files.Count >= 200) break;
        }

        if (files.Count == 0) return new();

        var result = new Dictionary<int, LockingProcess>();
        uint handle = 0;
        string key = Guid.NewGuid().ToString("N");
        if (NativeMethods.RmStartSession(out handle, 0, key) != 0) return new();
        try
        {
            var arr = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (NativeMethods.RmRegisterResources(handle, (uint)arr.Length, arr, 0, null, 0, null) != 0)
                return new();

            uint needed = 0, count = 0, reboot = 0;
            int rc = NativeMethods.RmGetList(handle, out needed, ref count, null, ref reboot);
            if (rc == NativeMethods.ERROR_MORE_DATA && needed > 0)
            {
                var infos = new NativeMethods.RM_PROCESS_INFO[needed];
                count = needed;
                rc = NativeMethods.RmGetList(handle, out needed, ref count, infos, ref reboot);
                if (rc == 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        var info = infos[i];
                        int pid = info.Process.dwProcessId;
                        if (info.ApplicationType == NativeMethods.RM_APP_TYPE.RmCritical ||
                            info.ApplicationType == NativeMethods.RM_APP_TYPE.RmExplorer) continue;
                        string? img = Proc.ImagePath((uint)pid);
                        string name = !string.IsNullOrWhiteSpace(img) ? Path.GetFileName(img) : info.strAppName;
                        if (!IsSafeToClose(pid, name)) continue;
                        result[pid] = new LockingProcess(
                            pid,
                            name,
                            img,
                            info.ApplicationType == NativeMethods.RM_APP_TYPE.RmService,
                            string.IsNullOrWhiteSpace(info.strServiceShortName) ? null : info.strServiceShortName);
                    }
                }
            }
        }
        catch { }
        finally { NativeMethods.RmEndSession(handle); }

        return result.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Stops any locking services, tries graceful window close, then terminates remaining processes.</summary>
    public static async Task<int> CloseProcessesAsync(IEnumerable<LockingProcess> processes, Action<string>? log = null)
    {
        var list = processes.Where(p => IsSafeToClose(p.Pid, p.Name)).DistinctBy(p => p.Pid).ToList();
        if (list.Count == 0) return 0;

        int closed = 0;

        // 1. Stop services cleanly first so SCM doesn't immediately respawn them.
        foreach (var svc in list.Where(p => p.IsService && !string.IsNullOrWhiteSpace(p.ServiceName)))
        {
            log?.Invoke(L.F("Stopping service {0}…", svc.ServiceName!));
            await StopServiceAndWaitAsync(svc.ServiceName!, 8000);
        }

        // 2. Ask GUI processes to close politely.
        var alive = new List<LockingProcess>();
        foreach (var lp in list)
        {
            try
            {
                using var p = Process.GetProcessById(lp.Pid);
                if (p.HasExited) { closed++; continue; }
                if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
                alive.Add(lp);
            }
            catch { closed++; }
        }

        if (alive.Count > 0)
            await Task.Delay(1200);

        // 3. Force terminate anything still running.
        foreach (var lp in alive)
        {
            try
            {
                using var p = Process.GetProcessById(lp.Pid);
                if (p.HasExited) { closed++; continue; }
                log?.Invoke(L.F("Closing {0}…", lp.Name));
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
                closed++;
            }
            catch { }
        }

        if (closed > 0) await Task.Delay(300);
        return closed;
    }

    /// <summary>Stops a Windows service and waits until it actually reaches STOPPED (or kills its PID on timeout).</summary>
    public static async Task<bool> StopServiceAndWaitAsync(string serviceName, int timeoutMs = 10_000)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        await Proc.RunAsync("sc.exe", $"stop \"{serviceName}\"", 15_000);

        var sw = Stopwatch.StartNew();
        int lastPid = 0;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (code, output, _) = await Proc.RunAsync("sc.exe", $"queryex \"{serviceName}\"", 5_000);
            if (code != 0) return true; // service doesn't exist
            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return true;

            var m = System.Text.RegularExpressions.Regex.Match(output, @"PID\s*:\s*(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int pid) && pid > 4)
                lastPid = pid;

            await Task.Delay(350);
        }

        // Still refusing to stop: kill the service process if safe.
        if (lastPid > 4)
        {
            try
            {
                using var p = Process.GetProcessById(lastPid);
                if (IsSafeToClose(p.Id, p.ProcessName))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static bool _privilegesEnabled;

    public static void EnableTakeOwnershipPrivileges()
    {
        if (_privilegesEnabled) return;
        _privilegesEnabled = true;
        foreach (var priv in new[] { "SeTakeOwnershipPrivilege", "SeRestorePrivilege", "SeBackupPrivilege" })
        {
            try
            {
                if (!NativeMethods.OpenProcessToken(Process.GetCurrentProcess().Handle,
                        NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out var token))
                    continue;
                try
                {
                    if (!NativeMethods.LookupPrivilegeValue(null, priv, out var luid)) continue;
                    var tp = new NativeMethods.TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Privileges = new NativeMethods.LUID_AND_ATTRIBUTES { Luid = luid, Attributes = NativeMethods.SE_PRIVILEGE_ENABLED }
                    };
                    NativeMethods.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
                finally { NativeMethods.CloseHandle(token); }
            }
            catch { }
        }
    }

    /// <summary>Takes ownership of a file or directory and grants Administrators FullControl.</summary>
    public static bool TryTakeOwnership(string path)
    {
        try
        {
            EnableTakeOwnershipPrivileges();
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                var sec = di.GetAccessControl(AccessControlSections.Owner);
                sec.SetOwner(admins);
                di.SetAccessControl(sec);

                sec = di.GetAccessControl(AccessControlSections.Access);
                sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(sec);
                return true;
            }
            if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                var sec = fi.GetAccessControl(AccessControlSections.Owner);
                sec.SetOwner(admins);
                fi.SetAccessControl(sec);

                sec = fi.GetAccessControl(AccessControlSections.Access);
                sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                fi.SetAccessControl(sec);
                return true;
            }
        }
        catch { }
        return false;
    }
}
