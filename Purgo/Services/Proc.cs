using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Purgo.Native;

namespace Purgo.Services;

public static class Proc
{
    public static async Task<(int Code, string Out, string Err)> RunAsync(string file, string args, int timeoutMs = 180_000)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + file);
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return (-1, await stdout, "Timed out");
        }
        return (p.ExitCode, await stdout, await stderr);
    }

    public static Task<(int Code, string Out, string Err)> PowerShellAsync(string script, int timeoutMs = 180_000)
    {
        string full = "[Console]::OutputEncoding=[Text.Encoding]::UTF8;$ProgressPreference='SilentlyContinue';" + script;
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        return RunAsync("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, timeoutMs);
    }

    public static void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (File.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else if (Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public static string? ImagePath(uint pid)
    {
        IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return NativeMethods.QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { NativeMethods.CloseHandle(h); }
    }
}

public static class CommandLine
{
    /// <summary>Splits an uninstall-style command line into executable and arguments.</summary>
    public static (string File, string Args) Split(string command)
    {
        string cmd = Environment.ExpandEnvironmentVariables(command.Trim());
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            if (end > 0) return (cmd[1..end], cmd[(end + 1)..].Trim());
        }
        foreach (var ext in new[] { ".exe", ".msi", ".cmd", ".bat", ".vbs", ".ps1", ".msc" })
        {
            int idx = cmd.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                int stop = idx + ext.Length;
                if (stop == cmd.Length || cmd[stop] == ' ' || cmd[stop] == '"')
                    return (cmd[..stop].Trim('"'), cmd[stop..].Trim().TrimStart('"').Trim());
            }
        }
        int space = cmd.IndexOf(' ');
        return space > 0 ? (cmd[..space], cmd[(space + 1)..].Trim()) : (cmd, "");
    }

    /// <summary>Best-effort extraction of the executable path a command refers to.</summary>
    public static string? ExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var (file, args) = Split(command);
        if (file.EndsWith("rundll32.exe", StringComparison.OrdinalIgnoreCase) && args.Length > 0)
            file = args.Split(',')[0].Trim('"', ' ');
        return file;
    }
}

/// <summary>
/// Waits for an uninstaller process, every child process it spawns, and any detached temp/install-dir
/// helper processes (Inno _iu*.tmp, NSIS Au_.exe/Un_A.exe, Squirrel Update.exe, MSI helpers).
/// </summary>
public static class ProcessTree
{
    private readonly record struct Entry(uint Pid, uint Parent, string Name);

    private static List<Entry> Snapshot()
    {
        var list = new List<Entry>(256);
        IntPtr snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
        try
        {
            var e = new NativeMethods.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>() };
            if (!NativeMethods.Process32FirstW(snap, ref e)) return list;
            do list.Add(new Entry(e.th32ProcessID, e.th32ParentProcessID, e.szExeFile));
            while (NativeMethods.Process32NextW(snap, ref e));
        }
        finally { NativeMethods.CloseHandle(snap); }
        return list;
    }

    public static async Task WaitAsync(int rootPid, Action<string>? onNewProcess, CancellationToken skip,
        string? installDir = null, bool isMsi = false)
    {
        var initialSnap = Snapshot();
        var baselinePids = new HashSet<uint>(initialSnap.Select(e => e.Pid));
        baselinePids.Remove((uint)rootPid);

        var tracked = new HashSet<uint> { (uint)rootPid };
        string? cleanInstall = string.IsNullOrWhiteSpace(installDir) ? null : installDir.TrimEnd('\\') + "\\";
        string tempPrefix = AppPaths.Temp.TrimEnd('\\') + "\\";

        int idleRounds = 0;
        while (!skip.IsCancellationRequested)
        {
            var snap = Snapshot();
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var e in snap)
                {
                    if (tracked.Contains(e.Pid)) continue;
                    if (e.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) continue;

                    bool adopt = tracked.Contains(e.Parent);

                    // Catch detached uninstallers launched via services / Explorer / ShellExecute
                    // that weren't running before we started the uninstaller.
                    if (!adopt && !baselinePids.Contains(e.Pid))
                    {
                        if (isMsi && e.Name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
                            adopt = true;
                        else if (IsKnownTempUninstaller(e.Name))
                            adopt = true;
                        else if (cleanInstall != null)
                        {
                            string? img = Proc.ImagePath(e.Pid);
                            if (img != null && img.StartsWith(cleanInstall, StringComparison.OrdinalIgnoreCase))
                                adopt = true;
                        }
                        else if (e.Name.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
                                 e.Name.Equals("setup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            string? img = Proc.ImagePath(e.Pid);
                            if (img != null && img.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
                                adopt = true;
                        }
                    }

                    if (adopt)
                    {
                        tracked.Add(e.Pid);
                        onNewProcess?.Invoke(e.Name);
                        grew = true;
                    }
                }
            }

            bool alive = snap.Any(e => tracked.Contains(e.Pid));
            idleRounds = alive ? 0 : idleRounds + 1;
            if (idleRounds >= 6) return;
            try { await Task.Delay(200, skip); } catch (OperationCanceledException) { return; }
        }
    }

    private static bool IsKnownTempUninstaller(string exeName) =>
        exeName.Equals("Au_.exe", StringComparison.OrdinalIgnoreCase) ||
        exeName.Equals("Un_A.exe", StringComparison.OrdinalIgnoreCase) ||
        (exeName.StartsWith("_iu", StringComparison.OrdinalIgnoreCase) && exeName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    public static bool IsRunning(params string[] processNames) =>
        processNames.Any(n =>
        {
            var procs = Process.GetProcessesByName(n);
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return any;
        });
}
