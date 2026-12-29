using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Purgo.Core;
using Purgo.Models;

namespace Purgo.Services;

public sealed record UninstallOutcome(bool Launched, bool UninstallerMissing, int? ExitCode, string? Error);

public static class UninstallRunner
{
    public static (string File, string Args)? BuildCommand(InstalledProgram p, bool quiet)
    {
        // Prefer QuietUninstallString when quiet is requested (even for MSI, unless it's broken).
        if (quiet && !string.IsNullOrWhiteSpace(p.QuietUninstallString))
        {
            var (qf, qa) = CommandLine.Split(p.QuietUninstallString);
            if (!Path.IsPathRooted(qf) || File.Exists(qf))
            {
                if (IsMsiExec(qf))
                {
                    qa = Regex.Replace(qa, @"(?i)[/-]I(?=\s*\{)", "/X");
                    if (!qa.Contains("/q", StringComparison.OrdinalIgnoreCase)) qa += " /qn /norestart";
                }
                return (qf, qa);
            }
        }

        if (p.IsMsi && p.ProductCode != null)
        {
            string args = "/X" + p.ProductCode;
            if (quiet) args += " /qn /norestart";
            return ("msiexec.exe", args);
        }

        string? cmd = p.UninstallString ?? p.QuietUninstallString;
        if (string.IsNullOrWhiteSpace(cmd)) return null;

        var (file, arguments) = CommandLine.Split(cmd);
        if (IsMsiExec(file))
        {
            arguments = Regex.Replace(arguments, @"(?i)[/-]I(?=\s*\{)", "/X");
            if (quiet && !arguments.Contains("/q", StringComparison.OrdinalIgnoreCase)) arguments += " /qn /norestart";
        }
        else if (IsEdge(p))
        {
            if (!arguments.Contains("--force-uninstall", StringComparison.OrdinalIgnoreCase)) arguments += " --force-uninstall";
        }
        else if (quiet)
        {
            if (p.InstallerType == "Inno Setup" && !arguments.Contains("/SILENT", StringComparison.OrdinalIgnoreCase))
                arguments = (arguments + " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
            else if (p.InstallerType == "NSIS" && !Regex.IsMatch(arguments, @"(^|\s)/S(\s|$)"))
                arguments = (arguments + " /S").Trim();
            else if (p.InstallerType == "Squirrel" && !arguments.Contains(" -s", StringComparison.OrdinalIgnoreCase))
                arguments = (arguments + " -s").Trim();
            else if (p.InstallerType == "WiX Burn" && !arguments.Contains("/quiet", StringComparison.OrdinalIgnoreCase))
                arguments = (arguments + " /uninstall /quiet /norestart").Trim();
        }
        return (file, arguments);
    }

    private static bool IsMsiExec(string file) =>
        file.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
        file.Equals("msiexec", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Microsoft Edge browser itself (not the WebView2 runtime other apps depend on).</summary>
    public static bool IsEdge(InstalledProgram p) =>
        p.UninstallString != null && Regex.IsMatch(p.UninstallString, @"setup\.exe""?\s.*--msedge(\s|$)", RegexOptions.IgnoreCase);

    /// <summary>
    /// Edge's uninstaller quietly does nothing in most regions. Closing Edge, setting the
    /// documented EdgeUpdateDev\AllowUninstall policy and passing --force-uninstall lets it run.
    /// Returns an action that puts the temporary changes back.
    /// </summary>
    private static Action PrepareEdge(Action<string> log)
    {
        foreach (var proc in Process.GetProcessesByName("msedge"))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
        }
        log(L.T("Closed Microsoft Edge."));

        bool createdValue = false;
        try
        {
            using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = hklm32.CreateSubKey(@"SOFTWARE\Microsoft\EdgeUpdateDev", writable: true);
            if (key.GetValue("AllowUninstall") == null)
            {
                key.SetValue("AllowUninstall", 1, RegistryValueKind.DWord);
                createdValue = true;
            }
        }
        catch (Exception ex) { log(L.T("Could not allow the Edge uninstall: ") + ex.Message); }

        // Older Edge builds also check for this legacy stub before agreeing to uninstall.
        string stub = Path.Combine(AppPaths.Windows, @"SystemApps\Microsoft.MicrosoftEdge_8wekyb3d8bbwe\MicrosoftEdge.exe");
        bool createdStub = false;
        try
        {
            if (!File.Exists(stub))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
                File.WriteAllBytes(stub, Array.Empty<byte>());
                createdStub = true;
            }
        }
        catch { /* not needed on current builds */ }

        return () =>
        {
            if (createdValue)
            {
                try
                {
                    using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                    using var key = hklm32.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdateDev", writable: true);
                    key?.DeleteValue("AllowUninstall", throwOnMissingValue: false);
                }
                catch { }
            }
            if (createdStub) try { File.Delete(stub); } catch { }
        };
    }

    public static async Task<UninstallOutcome> RunAsync(InstalledProgram p, bool quiet, Action<string> log, CancellationToken skipWait)
    {
        var cmd = BuildCommand(p, quiet);
        if (cmd == null) return new(false, true, null, L.T("The program has no uninstall command."));
        var (file, args) = cmd.Value;

        // Check actual target binary (handles rundll32 "C:\...\foo.dll",Uninstall properly).
        string? checkExe = CommandLine.ExecutablePath($"{(file.Contains(' ') ? $"\"{file}\"" : file)} {args}".Trim());
        if (checkExe != null && Path.IsPathRooted(checkExe) && !File.Exists(checkExe))
            return new(false, true, null, L.T("The uninstaller file no longer exists: ") + checkExe);
        if (Path.IsPathRooted(file) && !File.Exists(file))
            return new(false, true, null, L.T("The uninstaller file no longer exists: ") + file);

        Action? cleanup = IsEdge(p) ? PrepareEdge(log) : null;
        try { return await StartAndWaitAsync(file, args, p.InstallLocation, p.IsMsi || IsMsiExec(file), log, skipWait); }
        finally { cleanup?.Invoke(); }
    }

    private static async Task<UninstallOutcome> StartAndWaitAsync(string file, string args, string? installDir, bool isMsi,
        Action<string> log, CancellationToken skipWait)
    {
        Process? process;
        // Never use installDir as WorkingDirectory: holding a handle to the install folder prevents the uninstaller from deleting it.
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            WorkingDirectory = AppPaths.Temp,
        };
        try
        {
            process = Process.Start(psi);
        }
        catch (Win32Exception)
        {
            // Some uninstallers demand ShellExecute (elevation manifests, .cmd wrappers, steam:// URLs).
            psi.UseShellExecute = true;
            process = Process.Start(psi);
        }
        if (process == null) return new(false, false, null, L.T("The uninstaller did not start."));

        log(L.F("Running {0}", $"{Path.GetFileName(file)} {args}".TrimEnd()));
        await ProcessTree.WaitAsync(process.Id, name => log(L.F("Uninstaller started {0}", name)), skipWait, installDir, isMsi);

        int? code = null;
        try { if (process.HasExited) code = process.ExitCode; } catch { }
        process.Dispose();
        return new(true, false, code, null);
    }
}

public static class StoreAppService
{
    public static async Task<List<StoreApp>> LoadAsync()
    {
        const string script =
            "Get-AppxPackage -PackageTypeFilter Main | Where-Object { -not $_.IsFramework } | " +
            "Select-Object Name,PackageFullName,PackageFamilyName,Publisher,Version,InstallLocation,NonRemovable," +
            "@{n='Sig';e={\"$($_.SignatureKind)\"}} | ConvertTo-Json -Depth 2 -Compress";
        var (_, output, _) = await Proc.PowerShellAsync(script);
        var list = new List<StoreApp>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        using var doc = System.Text.Json.JsonDocument.Parse(output.Trim());
        var items = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().ToList()
            : new List<System.Text.Json.JsonElement> { doc.RootElement };

        foreach (var e in items)
        {
            string Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
            string name = Str("Name");
            string location = Str("InstallLocation");
            var (display, publisher, logo) = ReadManifest(location, name, Str("PackageFullName"));
            list.Add(new StoreApp
            {
                Name = name,
                DisplayName = string.IsNullOrWhiteSpace(display) ? name : display,
                FullName = Str("PackageFullName"),
                FamilyName = Str("PackageFamilyName"),
                Publisher = string.IsNullOrWhiteSpace(publisher) ? PublisherFromDn(Str("Publisher")) : publisher,
                Version = Str("Version"),
                InstallLocation = location,
                Signature = Str("Sig"),
                NonRemovable = e.TryGetProperty("NonRemovable", out var nr) && nr.ValueKind == System.Text.Json.JsonValueKind.True,
                Icon = logo == null ? null : IconLoader.FromImageFile(logo, 48),
            });
        }
        return list.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string PublisherFromDn(string dn)
    {
        var m = Regex.Match(dn, @"CN=([^,]+)");
        return m.Success ? m.Groups[1].Value.Trim('"') : dn;
    }

    private static (string? Display, string? Publisher, string? Logo) ReadManifest(string location, string name, string fullName)
    {
        try
        {
            string manifest = Path.Combine(location, "AppxManifest.xml");
            if (!File.Exists(manifest)) return (null, null, null);
            var xml = System.Xml.Linq.XDocument.Load(manifest);
            var props = xml.Root?.Elements().FirstOrDefault(x => x.Name.LocalName == "Properties");
            string? Get(string n) => props?.Elements().FirstOrDefault(x => x.Name.LocalName == n)?.Value;

            string? display = Resolve(Get("DisplayName"), name, fullName);
            string? publisher = Resolve(Get("PublisherDisplayName"), name, fullName);
            string? logo = FindLogo(location, Get("Logo"));
            return (display, publisher, logo);
        }
        catch { return (null, null, null); }
    }

    private static string? Resolve(string? value, string name, string fullName)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return value;
        string key = value["ms-resource:".Length..];
        var candidates = key.StartsWith("//")
            ? new[] { "ms-resource:" + key }
            : key.Contains('/')
                ? new[] { $"ms-resource://{name}/{key.TrimStart('/')}", $"ms-resource://{name}/resources/{key.TrimStart('/')}" }
                : new[] { $"ms-resource://{name}/resources/{key}", $"ms-resource://{name}/{key}" };
        foreach (var c in candidates)
        {
            var resolved = ShellOps.LoadIndirectString($"@{{{fullName}? {c}}}");
            if (!string.IsNullOrWhiteSpace(resolved) && !resolved.StartsWith("ms-resource:")) return resolved;
        }
        return null;
    }

    private static string? FindLogo(string location, string? logo)
    {
        if (string.IsNullOrWhiteSpace(logo)) return null;
        string path = Path.Combine(location, logo);
        if (File.Exists(path)) return path;
        string? dir = Path.GetDirectoryName(path);
        if (dir == null || !Directory.Exists(dir)) return null;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        foreach (var q in new[] { ".scale-200", ".scale-150", ".scale-100", ".targetsize-48", ".scale-400" })
            if (File.Exists(Path.Combine(dir, stem + q + ext))) return Path.Combine(dir, stem + q + ext);
        return Directory.EnumerateFiles(dir, stem + "*" + ext).FirstOrDefault();
    }

    public static async Task<string?> RemoveAsync(StoreApp app, bool removeProvisioned = false)
    {
        string pkg = app.FullName.Replace("'", "''");
        string name = app.Name.Replace("'", "''");
        string script = removeProvisioned
            ? $@"
try {{
  try {{ Remove-AppxPackage -Package '{pkg}' -AllUsers -ErrorAction Stop }}
  catch {{ Remove-AppxPackage -Package '{pkg}' -ErrorAction Stop }}
  Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue |
    Where-Object {{ $_.DisplayName -eq '{name}' }} |
    Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Out-Null
  'OK'
}} catch {{ 'ERR:' + $_.Exception.Message }}"
            : $"try {{ Remove-AppxPackage -Package '{pkg}' -ErrorAction Stop; 'OK' }} catch {{ 'ERR:' + $_.Exception.Message }}";

        var (_, output, err) = await Proc.PowerShellAsync(script, 600_000);
        output = output.Trim();
        if (output.EndsWith("OK")) return null;
        return output.StartsWith("ERR:") ? output[4..].Trim() : string.IsNullOrWhiteSpace(err) ? "Removal failed." : err.Trim();
    }
}
