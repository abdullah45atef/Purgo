using System.Security.Cryptography;

namespace Purgo.Services;

/// <summary>
/// Overwrites file contents before deleting so the data cannot be recovered with undelete tools.
/// Never traverses symlinks or NTFS junctions to prevent destroying data outside the selected folder.
/// </summary>
public static class Shredder
{
    private const int BufferSize = 1 << 20;

    public static void Shred(string path, int passes, Action<long> written, CancellationToken ct)
    {
        // If the target itself is a reparse point (symlink/junction), remove ONLY the link.
        if (ShellOps.IsReparsePoint(path))
        {
            if (Directory.Exists(path)) Directory.Delete(path, false);
            else if (File.Exists(path)) File.Delete(path);
            return;
        }

        if (Directory.Exists(path))
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            // Remove nested reparse points directly without descending into their targets.
            var allDirs = Directory.EnumerateDirectories(path, "*", opts).ToList();
            foreach (var container in allDirs.Append(path))
            {
                foreach (var entry in ShellOps.SafeEnumerate(() => Directory.EnumerateFileSystemEntries(container)))
                {
                    if (!ShellOps.IsReparsePoint(entry)) continue;
                    if (Directory.Exists(entry)) Directory.Delete(entry, false);
                    else File.Delete(entry);
                }
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", opts))
                ShredFile(file, passes, written, ct);

            foreach (var dir in allDirs.OrderByDescending(d => d.Length).Append(path))
                RemoveDirectory(dir);
        }
        else if (File.Exists(path))
        {
            ShredFile(path, passes, written, ct);
        }
    }

    private static void ShredFile(string path, int passes, Action<long> written, CancellationToken ct)
    {
        File.SetAttributes(path, FileAttributes.Normal);
        long length = new FileInfo(path).Length;
        var buffer = new byte[BufferSize];

        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            for (int pass = 0; pass < passes; pass++)
            {
                // 1 pass: random. 3 passes (DoD 5220.22-M): zeros, ones, random. 7 passes repeat that cycle.
                int pattern = passes == 1 ? 2 : pass % 3;
                if (pattern == 0) Array.Clear(buffer);
                else if (pattern == 1) Array.Fill(buffer, (byte)0xFF);

                fs.Position = 0;
                long left = length;
                while (left > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(buffer.Length, left);
                    if (pattern == 2) RandomNumberGenerator.Fill(buffer.AsSpan(0, n));
                    fs.Write(buffer, 0, n);
                    left -= n;
                    written(n);
                }
                fs.Flush(true);
            }
            fs.SetLength(0);
        }

        string current = path;
        string dir = Path.GetDirectoryName(path)!;
        for (int i = 0; i < 3; i++)
        {
            string next = Path.Combine(dir, RandomName(Path.GetFileName(current).Length));
            try { File.Move(current, next); current = next; } catch { break; }
        }
        var stamp = new DateTime(2000, 1, 1);
        try
        {
            File.SetCreationTime(current, stamp);
            File.SetLastWriteTime(current, stamp);
            File.SetLastAccessTime(current, stamp);
        }
        catch { }
        File.Delete(current);
    }

    private static void RemoveDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { File.SetAttributes(dir, FileAttributes.Normal); } catch { }
        string parent = Path.GetDirectoryName(dir)!;
        string target = Path.Combine(parent, RandomName(Path.GetFileName(dir).Length));
        try { Directory.Move(dir, target); dir = target; } catch { }
        Directory.Delete(dir, false);
    }

    private static string RandomName(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        length = Math.Clamp(length, 8, 32);
        return string.Create(length, 0, (span, _) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }
}
