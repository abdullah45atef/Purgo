using Purgo.Models;

namespace Purgo.Services;

public static class JunkService
{
    private sealed record Target(string Dir, string Pattern = "*", bool Recursive = true, double MinAgeHours = 0);

    public static List<JunkCategory> Categories()
    {
        string win = AppPaths.Windows;
        string local = AppPaths.Local;

        return new List<JunkCategory>
        {
            Files("Temporary files", "Files programs left in your temp folder", "System",
                () => new[] { new Target(AppPaths.Temp, MinAgeHours: 2) }),
            Files("Windows temporary files", "System-wide temp folder", "System",
                () => new[] { new Target(Path.Combine(win, "Temp"), MinAgeHours: 2) }),
            WindowsUpdateCache(),
            Files("Delivery Optimization", "Update files cached to share with other PCs", "System",
                () => new[] { new Target(Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache")) }),
            Files("Error reports", "Windows Error Reporting archives and queues", "System",
                () => new[]
                {
                    new Target(Path.Combine(AppPaths.ProgramData, @"Microsoft\Windows\WER\ReportArchive")),
                    new Target(Path.Combine(AppPaths.ProgramData, @"Microsoft\Windows\WER\ReportQueue")),
                    new Target(Path.Combine(local, @"Microsoft\Windows\WER")),
                }),
            Files("Crash dumps", "Memory dumps written when programs crash", "System",
                () => new[]
                {
                    new Target(Path.Combine(local, "CrashDumps")),
                    new Target(Path.Combine(win, "Minidump")),
                    new Target(win, "MEMORY.DMP", Recursive: false),
                }),
            Files("Thumbnail cache", "Rebuilt automatically by Explorer when needed", "System",
                () => new[]
                {
                    new Target(Path.Combine(local, @"Microsoft\Windows\Explorer"), "thumbcache_*.db", false),
                    new Target(Path.Combine(local, @"Microsoft\Windows\Explorer"), "iconcache_*.db", false),
                }),
            RecycleBin(),

            Files("Google Chrome cache", "Cached pages, scripts and images", "Browsers",
                () => ChromiumCache(Path.Combine(local, @"Google\Chrome\User Data"))),
            Files("Microsoft Edge cache", "Cached pages, scripts and images", "Browsers",
                () => ChromiumCache(Path.Combine(local, @"Microsoft\Edge\User Data"))),
            Files("Brave cache", "Cached pages, scripts and images", "Browsers",
                () => ChromiumCache(Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data"))),
            Files("Vivaldi cache", "Cached pages, scripts and images", "Browsers",
                () => ChromiumCache(Path.Combine(local, @"Vivaldi\User Data"))),
            Files("Opera & Opera GX cache", "Cached pages, scripts and images", "Browsers",
                () => OperaCache(local)),
            Files("Firefox & Gecko browsers cache", "Cached pages, scripts and images (Firefox, LibreWolf, Waterfox, Zen)", "Browsers",
                () => GeckoCache(local)),

            Files("Recent items", "The list of recently opened files and jump lists", "Privacy",
                () => new[]
                {
                    new Target(Path.Combine(AppPaths.Roaming, @"Microsoft\Windows\Recent"), "*.lnk", false),
                    new Target(Path.Combine(AppPaths.Roaming, @"Microsoft\Windows\Recent\AutomaticDestinations")),
                    new Target(Path.Combine(AppPaths.Roaming, @"Microsoft\Windows\Recent\CustomDestinations")),
                }),
            RegistryValues("Run dialog history", "Commands typed into Win+R", "Privacy",
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU"),
            RegistryValues("Explorer address history", "Paths typed into the Explorer address bar", "Privacy",
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths"),
        };
    }

    private static IEnumerable<Target> ChromiumCache(string userData)
    {
        if (!Directory.Exists(userData)) yield break;
        foreach (var profile in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(userData)))
        {
            if (!File.Exists(Path.Combine(profile, "Preferences"))) continue;
            yield return new Target(Path.Combine(profile, "Cache"));
            yield return new Target(Path.Combine(profile, "Code Cache"));
            yield return new Target(Path.Combine(profile, "GPUCache"));
            yield return new Target(Path.Combine(profile, @"Service Worker\CacheStorage"));
        }
        yield return new Target(Path.Combine(userData, "ShaderCache"));
        yield return new Target(Path.Combine(userData, "GrShaderCache"));
    }

    private static IEnumerable<Target> OperaCache(string local)
    {
        foreach (var rel in new[] { @"Opera Software\Opera Stable", @"Opera Software\Opera GX Stable" })
        {
            string dir = Path.Combine(local, rel);
            if (!Directory.Exists(dir)) continue;
            yield return new Target(Path.Combine(dir, "Cache"));
            yield return new Target(Path.Combine(dir, "Code Cache"));
            yield return new Target(Path.Combine(dir, "GPUCache"));
        }
    }

    private static IEnumerable<Target> GeckoCache(string local)
    {
        foreach (var rel in new[] { @"Mozilla\Firefox\Profiles", @"librewolf\Profiles", @"Waterfox\Profiles", @"Floorp\Profiles", @"zen\Profiles" })
        {
            string profiles = Path.Combine(local, rel);
            if (!Directory.Exists(profiles)) continue;
            foreach (var p in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(profiles)))
                yield return new Target(Path.Combine(p, "cache2"));
        }
    }

    /// <summary>Safely stops wuauserv before cleaning SoftwareDistribution\Download, then restarts it if it was running.</summary>
    private static JunkCategory WindowsUpdateCache()
    {
        string dir = Path.Combine(AppPaths.Windows, @"SoftwareDistribution\Download");
        var cat = Files("Windows Update cache", "Downloaded update packages that are already installed", "System",
            () => new[] { new Target(dir) });

        var innerClean = cat.Clean;
        return new JunkCategory
        {
            Name = "Windows Update cache",
            Description = "Downloaded update packages that are already installed",
            Group = "System",
            Scan = cat.Scan,
            Clean = (c, ct) =>
            {
                bool wasRunning = false;
                try
                {
                    var (_, qOut, _) = Proc.RunAsync("sc.exe", "query wuauserv", 5_000).GetAwaiter().GetResult();
                    wasRunning = qOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
                    if (wasRunning)
                        ProcessUnlocker.StopServiceAndWaitAsync("wuauserv", 8_000).GetAwaiter().GetResult();
                }
                catch { }
                try { return innerClean(c, ct); }
                finally
                {
                    if (wasRunning)
                        try { Proc.RunAsync("sc.exe", "start wuauserv", 10_000).GetAwaiter().GetResult(); } catch { }
                }
            }
        };
    }

    private static JunkCategory Files(string name, string description, string group, Func<IEnumerable<Target>> targets) => new()
    {
        Name = name,
        Description = description,
        Group = group,
        Scan = (cat, ct) =>
        {
            cat.Files.Clear();
            long size = 0;
            foreach (var t in targets().Where(t => Directory.Exists(t.Dir)))
            {
                var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = t.Recursive, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in ShellOps.SafeEnumerate(() => Directory.EnumerateFiles(t.Dir, t.Pattern, opts)))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(file);
                        if (t.MinAgeHours > 0 && (DateTime.Now - fi.LastWriteTime).TotalHours < t.MinAgeHours) continue;
                        size += fi.Length;
                        cat.Files.Add(file);
                    }
                    catch { }
                }
            }
            return (size, cat.Files.Count);
        },
        Clean = (cat, ct) =>
        {
            long freed = 0;
            int failed = 0;
            foreach (var file in cat.Files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    long len = new FileInfo(file).Length;
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    freed += len;
                }
                catch { failed++; }
            }
            foreach (var t in targets().Where(t => Directory.Exists(t.Dir) && t.Recursive))
                RemoveEmptyDirs(t.Dir, t.MinAgeHours);
            cat.Files.Clear();
            return (freed, failed);
        }
    };

    private static void RemoveEmptyDirs(string root, double minAgeHours)
    {
        var dirs = ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(root, "*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }));
        foreach (var d in dirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (minAgeHours > 0 && (DateTime.Now - Directory.GetLastWriteTime(d)).TotalHours < minAgeHours) continue;
                if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
            }
            catch { }
        }
    }

    private static JunkCategory RecycleBin() => new()
    {
        Name = "Recycle Bin",
        Description = "Files you already deleted",
        Group = "System",
        Scan = (cat, _) =>
        {
            var (size, items) = ShellOps.QueryRecycleBin();
            return (size, (int)items);
        },
        Clean = (cat, _) =>
        {
            var (size, _) = ShellOps.QueryRecycleBin();
            bool ok = ShellOps.EmptyRecycleBin();
            return ok ? (size, 0) : (0, 1);
        }
    };

    private static JunkCategory RegistryValues(string name, string description, string group, string key) => new()
    {
        Name = name,
        Description = description,
        Group = group,
        Scan = (cat, _) =>
        {
            using var k = Reg.Open(key);
            return (0, k?.GetValueNames().Length ?? 0);
        },
        Clean = (cat, _) =>
        {
            using var k = Reg.Open(key, writable: true);
            int failed = 0;
            if (k != null)
                foreach (var v in k.GetValueNames())
                    try { k.DeleteValue(v); } catch { failed++; }
            return (0, failed);
        }
    };
}
