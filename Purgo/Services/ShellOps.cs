using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Purgo.Native;

namespace Purgo.Services;

public static class ShellOps
{
    /// <summary>Sends a file or folder to the Recycle Bin without any UI. Returns false on failure.</summary>
    public static bool Recycle(string path)
    {
        if (IsReparsePoint(path)) return false; // Never let shell traverse junctions into external targets.
        var op = new NativeMethods.SHFILEOPSTRUCT
        {
            wFunc = NativeMethods.FO_DELETE,
            pFrom = path + "\0",
            fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION |
                              NativeMethods.FOF_SILENT | NativeMethods.FOF_NOERRORUI),
        };
        int rc = NativeMethods.SHFileOperation(ref op);
        return rc == 0 && op.fAnyOperationsAborted == 0 && !File.Exists(path) && !Directory.Exists(path);
    }

    public static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    /// <summary>Deletes permanently without traversing symlinks/junctions; takes ownership on ACL errors; schedules locked items on reboot.</summary>
    public static (bool Deleted, bool Scheduled) DeletePermanently(string path)
    {
        // If the target itself is a symlink or junction, remove ONLY the link, never its destination.
        if (IsReparsePoint(path))
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, false);
                else if (File.Exists(path)) File.Delete(path);
                return (!File.Exists(path) && !Directory.Exists(path), false);
            }
            catch
            {
                return (false, NativeMethods.MoveFileEx(path, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT));
            }
        }

        if (File.Exists(path))
            return DeleteFileInternal(path);

        if (!Directory.Exists(path)) return (true, false);

        bool scheduled = false;

        // First remove any nested reparse points (junctions/symlinks) directly without recursing into them.
        var allDirs = SafeEnumerate(() => Directory.EnumerateDirectories(path, "*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }));

        // Also check direct reparse-point entries inside every non-reparse directory so junctions don't block Directory.Delete.
        var containerDirs = new List<string>(allDirs) { path };
        foreach (var container in containerDirs)
        {
            foreach (var entry in SafeEnumerate(() => Directory.EnumerateFileSystemEntries(container)))
            {
                if (!IsReparsePoint(entry)) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, false);
                    else File.Delete(entry);
                }
                catch { scheduled |= NativeMethods.MoveFileEx(entry, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT); }
            }
        }

        foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(path, "*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })))
        {
            var (del, sched) = DeleteFileInternal(file);
            if (!del) scheduled |= sched;
        }

        var dirs = SafeEnumerate(() => Directory.EnumerateDirectories(path, "*",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            .OrderByDescending(d => d.Length).Append(path);

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            if (!TryDeleteDirectory(dir))
            {
                if (ProcessUnlocker.TryTakeOwnership(dir) && TryDeleteDirectory(dir)) continue;
                scheduled |= NativeMethods.MoveFileEx(dir, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT);
            }
        }
        return (!Directory.Exists(path), scheduled);
    }

    private static (bool Deleted, bool Scheduled) DeleteFileInternal(string file)
    {
        try
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
            return (true, false);
        }
        catch (UnauthorizedAccessException)
        {
            if (ProcessUnlocker.TryTakeOwnership(file))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    return (true, false);
                }
                catch { }
            }
            return (false, NativeMethods.MoveFileEx(file, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT));
        }
        catch
        {
            return (false, NativeMethods.MoveFileEx(file, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT));
        }
    }

    private static bool TryDeleteDirectory(string dir)
    {
        try
        {
            File.SetAttributes(dir, FileAttributes.Normal);
            Directory.Delete(dir, false);
            return true;
        }
        catch { return false; }
    }

    public static IEnumerable<string> SafeEnumerate(Func<IEnumerable<string>> source)
    {
        try { return source().ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static long DirectorySize(string path, int maxFiles = 200_000)
    {
        long total = 0;
        int count = 0;
        try
        {
            if (IsReparsePoint(path)) return 0;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", opts))
            {
                total += f.Length;
                if (++count > maxFiles) break;
            }
        }
        catch { }
        return total;
    }

    public static (long Size, long Items) QueryRecycleBin()
    {
        var info = new NativeMethods.SHQUERYRBINFO { cbSize = Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>() };
        return NativeMethods.SHQueryRecycleBin(null, ref info) == 0 ? (info.i64Size, info.i64NumItems) : (0, 0);
    }

    public static bool EmptyRecycleBin()
    {
        int hr = NativeMethods.SHEmptyRecycleBin(IntPtr.Zero, null,
            NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND);
        // S_OK (0) or E_UNEXPECTED (0x8000FFFF when already empty).
        return hr == 0 || unchecked((uint)hr) == 0x8000FFFF;
    }

    public static string? LoadIndirectString(string source)
    {
        var sb = new StringBuilder(1024);
        return NativeMethods.SHLoadIndirectString(source, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
    }

    /// <summary>Detects whether the physical drive holding the given path is an SSD (no seek penalty).</summary>
    public static bool IsOnSsd(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return false;
            string volume = $@"\\.\{root[..2]}";
            using var h = NativeMethods.CreateFileW(volume, 0, NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return false;

            var query = new NativeMethods.STORAGE_PROPERTY_QUERY
            {
                PropertyId = 7, // StorageDeviceSeekPenaltyProperty
                QueryType = 0,  // PropertyStandardQuery
                AdditionalParameters = new byte[1]
            };
            if (NativeMethods.DeviceIoControl(h, NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY,
                    ref query, (uint)Marshal.SizeOf(query),
                    out var desc, (uint)Marshal.SizeOf<NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
                    out _, IntPtr.Zero))
            {
                return !desc.IncursSeekPenalty;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Resolves the target of a .lnk file through the WScript.Shell COM object.</summary>
    public static string? ShortcutTarget(string lnkPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic link = shell.CreateShortcut(lnkPath);
                string target = link.TargetPath;
                Marshal.FinalReleaseComObject(link);
                return string.IsNullOrWhiteSpace(target) ? null : target;
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch { return null; }
    }

    /// <summary>Reads URL and IconFile from an Internet Shortcut (.url) file (Steam, Epic, web apps).</summary>
    public static (string? Url, string? IconFile) UrlShortcutInfo(string urlPath)
    {
        try
        {
            string? url = null, icon = null;
            foreach (var line in File.ReadLines(urlPath))
            {
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) url = line[4..].Trim();
                else if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase)) icon = line[9..].Trim();
            }
            return (url, icon);
        }
        catch { return (null, null); }
    }
}

public static class IconLoader
{
    /// <summary>Loads an icon from a "path,index" spec (DisplayIcon format). Safe to call off the UI thread.</summary>
    public static ImageSource? FromSpec(string? spec, int size = 48)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        string path = Environment.ExpandEnvironmentVariables(spec.Trim());
        int index = 0;
        int comma = path.LastIndexOf(',');
        if (comma > 2 && int.TryParse(path[(comma + 1)..].Trim(), out var idx))
        {
            index = idx;
            path = path[..comma];
        }
        path = path.Trim().Trim('"');
        if (!File.Exists(path)) return null;

        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            return FromImageFile(path, size);

        try
        {
            int hr = NativeMethods.SHDefExtractIconW(path, index, 0, out var large, out var small, (uint)(size | (16 << 16)));
            if (hr != 0 || large == IntPtr.Zero) return FromShell(path);
            try { return FromHIcon(large); }
            finally
            {
                NativeMethods.DestroyIcon(large);
                if (small != IntPtr.Zero) NativeMethods.DestroyIcon(small);
            }
        }
        catch { return null; }
    }

    public static ImageSource? FromShell(string path)
    {
        try
        {
            var info = new NativeMethods.SHFILEINFO();
            NativeMethods.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(info), NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);
            if (info.hIcon == IntPtr.Zero) return null;
            try { return FromHIcon(info.hIcon); }
            finally { NativeMethods.DestroyIcon(info.hIcon); }
        }
        catch { return null; }
    }

    public static ImageSource? FromImageFile(string path, int size = 48)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.DecodePixelWidth = size;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static ImageSource FromHIcon(IntPtr hIcon)
    {
        var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }
}
