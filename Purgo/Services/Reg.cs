using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Purgo.Native;

namespace Purgo.Services;

/// <summary>
/// Registry helpers. Paths are always full ("HKEY_LOCAL_MACHINE\SOFTWARE\...") and are opened
/// through the 64-bit view, so WOW6432Node paths are addressed literally.
/// </summary>
public static class Reg
{
    public const string HKLM = "HKEY_LOCAL_MACHINE";
    public const string HKCU = "HKEY_CURRENT_USER";

    private static readonly (string Name, string Short, RegistryHive Hive)[] Roots =
    {
        ("HKEY_LOCAL_MACHINE", "HKLM", RegistryHive.LocalMachine),
        ("HKEY_CURRENT_USER", "HKCU", RegistryHive.CurrentUser),
        ("HKEY_CLASSES_ROOT", "HKCR", RegistryHive.ClassesRoot),
        ("HKEY_USERS", "HKU", RegistryHive.Users),
    };

    public static (RegistryHive Hive, string Sub)? Split(string path)
    {
        int slash = path.IndexOf('\\');
        string root = slash < 0 ? path : path[..slash];
        string sub = slash < 0 ? "" : path[(slash + 1)..];
        foreach (var r in Roots)
            if (root.Equals(r.Name, StringComparison.OrdinalIgnoreCase) || root.Equals(r.Short, StringComparison.OrdinalIgnoreCase))
                return (r.Hive, sub);
        return null;
    }

    public static RegistryKey? Open(string path, bool writable = false)
    {
        var parts = Split(path);
        if (parts == null) return null;
        try
        {
            var root = RegistryKey.OpenBaseKey(parts.Value.Hive, RegistryView.Registry64);
            if (parts.Value.Sub.Length == 0) return root;
            using (root) return root.OpenSubKey(parts.Value.Sub, writable);
        }
        catch { return null; }
    }

    public static bool KeyExists(string path)
    {
        using var k = Open(path);
        return k != null;
    }

    public static bool ValueExists(string path, string name)
    {
        using var k = Open(path);
        return k != null && k.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    public static string? GetString(string path, string name)
    {
        using var k = Open(path);
        return k == null ? null : GetString(k, name);
    }

    public static string? GetString(RegistryKey key, string name)
    {
        try
        {
            var v = key.GetValue(name);
            return v switch
            {
                string s => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
                string[] arr => string.Join(" ", arr),
                int or long => v.ToString(),
                _ => null
            };
        }
        catch { return null; }
    }

    public static string? GetRawString(RegistryKey key, string name)
    {
        try { return key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string; }
        catch { return null; }
    }

    public static int GetInt(RegistryKey key, string name)
    {
        try
        {
            return key.GetValue(name) switch
            {
                int i => i,
                long l => (int)l,
                string s when int.TryParse(s, out var n) => n,
                _ => 0
            };
        }
        catch { return 0; }
    }

    public static ulong GetUInt(RegistryKey key, string name)
    {
        try
        {
            return key.GetValue(name) switch
            {
                int i => unchecked((uint)i),
                long l => unchecked((ulong)l),
                string s when ulong.TryParse(s, out var n) => n,
                _ => 0
            };
        }
        catch { return 0; }
    }

    public static string[] SubKeys(string path)
    {
        using var k = Open(path);
        try { return k?.GetSubKeyNames() ?? Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    public static DateTime? LastWriteTime(RegistryKey key)
    {
        try
        {
            int rc = NativeMethods.RegQueryInfoKey(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long ft);
            return rc == 0 && ft > 0 ? DateTime.FromFileTime(ft) : null;
        }
        catch { return null; }
    }

    public static void DeleteKey(string path)
    {
        int slash = path.LastIndexOf('\\');
        if (slash < 0) throw new InvalidOperationException("Refusing to delete a registry root.");
        string parentPath = path[..slash];
        string childName = path[(slash + 1)..];
        try
        {
            using var parent = Open(parentPath, writable: true)
                ?? throw new UnauthorizedAccessException("Parent key is not accessible.");
            parent.DeleteSubKeyTree(childName, throwOnMissingSubKey: false);
        }
        catch (UnauthorizedAccessException)
        {
            TryTakeKeyOwnershipRecursive(path);
            TryTakeKeyOwnership(parentPath);
            using var parent = Open(parentPath, writable: true)
                ?? throw new InvalidOperationException("Parent key is not accessible.");
            parent.DeleteSubKeyTree(childName, throwOnMissingSubKey: false);
        }
    }

    private static void TryTakeKeyOwnershipRecursive(string path, int depth = 0)
    {
        if (depth > 8) return;
        TryTakeKeyOwnership(path);
        foreach (var sub in SubKeys(path))
            TryTakeKeyOwnershipRecursive(path + "\\" + sub, depth + 1);
    }

    private static void TryTakeKeyOwnership(string path)
    {
        var parts = Split(path);
        if (parts == null || parts.Value.Sub.Length == 0) return;
        try
        {
            ProcessUnlocker.EnableTakeOwnershipPrivileges();
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            using var root = RegistryKey.OpenBaseKey(parts.Value.Hive, RegistryView.Registry64);
            using (var ownKey = root.OpenSubKey(parts.Value.Sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
            {
                if (ownKey != null)
                {
                    var sec = ownKey.GetAccessControl(AccessControlSections.Owner);
                    sec.SetOwner(admins);
                    ownKey.SetAccessControl(sec);
                }
            }
            using (var aclKey = root.OpenSubKey(parts.Value.Sub, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                if (aclKey != null)
                {
                    var sec = aclKey.GetAccessControl(AccessControlSections.Access);
                    sec.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    aclKey.SetAccessControl(sec);
                }
            }
        }
        catch { }
    }

    public static void DeleteValue(string path, string name)
    {
        using var key = Open(path, writable: true) ?? throw new InvalidOperationException("Key is not accessible.");
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    public static string Short(string path)
    {
        foreach (var r in Roots)
            if (path.StartsWith(r.Name, StringComparison.OrdinalIgnoreCase))
                return r.Short + path[r.Name.Length..];
        return path;
    }

    public static string Leaf(string path)
    {
        int slash = path.LastIndexOf('\\');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>Opens a new Regedit instance positioned at the given key without killing existing instances.</summary>
    public static void OpenInRegedit(string path)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit"))
            k.SetValue("LastKey", "Computer\\" + path);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("regedit.exe", "/m") { UseShellExecute = true });
    }
}

/// <summary>Writes .reg files that regedit / reg.exe can import back.</summary>
public static class RegExport
{
    private const string Header = "Windows Registry Editor Version 5.00\r\n\r\n";

    public static void ExportKey(string keyPath, string file)
    {
        using var key = Reg.Open(keyPath) ?? throw new InvalidOperationException("Key not found: " + keyPath);
        var sb = new StringBuilder(Header);
        WriteKey(sb, key, keyPath);
        File.WriteAllText(file, sb.ToString(), Encoding.Unicode);
    }

    public static bool ExportValue(string keyPath, string valueName, string file)
    {
        using var key = Reg.Open(keyPath);
        if (key == null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
            return false;
        var sb = new StringBuilder(Header);
        sb.Append('[').Append(keyPath).Append("]\r\n");
        WriteValue(sb, key, valueName);
        sb.Append("\r\n");
        File.WriteAllText(file, sb.ToString(), Encoding.Unicode);
        return true;
    }

    private static void WriteKey(StringBuilder sb, RegistryKey key, string path)
    {
        sb.Append('[').Append(path).Append("]\r\n");
        foreach (var name in key.GetValueNames()) WriteValue(sb, key, name);
        sb.Append("\r\n");
        foreach (var sub in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(sub);
                if (child != null) WriteKey(sb, child, path + "\\" + sub);
            }
            catch { /* unreadable subkey: skip */ }
        }
    }

    private static void WriteValue(StringBuilder sb, RegistryKey key, string name)
    {
        object? value;
        RegistryValueKind kind;
        try
        {
            kind = key.GetValueKind(name);
            value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch { return; }
        if (value == null) return;

        sb.Append(name.Length == 0 ? "@" : "\"" + Escape(name) + "\"").Append('=');
        switch (kind)
        {
            case RegistryValueKind.String:
                var s = (string)value;
                if (s.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) Hex(sb, "hex(1):", Encoding.Unicode.GetBytes(s + "\0"));
                else sb.Append('"').Append(Escape(s)).Append('"');
                break;
            case RegistryValueKind.DWord:
                sb.Append("dword:").Append(unchecked((uint)(int)value).ToString("x8"));
                break;
            case RegistryValueKind.QWord:
                Hex(sb, "hex(b):", BitConverter.GetBytes((long)value));
                break;
            case RegistryValueKind.ExpandString:
                Hex(sb, "hex(2):", Encoding.Unicode.GetBytes((string)value + "\0"));
                break;
            case RegistryValueKind.MultiString:
                var joined = string.Concat(((string[])value).Select(x => x + "\0")) + "\0";
                Hex(sb, "hex(7):", Encoding.Unicode.GetBytes(joined));
                break;
            case RegistryValueKind.Binary:
                Hex(sb, "hex:", (byte[])value);
                break;
            default:
                Hex(sb, "hex(0):", value as byte[] ?? Array.Empty<byte>());
                break;
        }
        sb.Append("\r\n");
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void Hex(StringBuilder sb, string prefix, byte[] bytes)
    {
        sb.Append(prefix);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(bytes[i].ToString("x2"));
        }
    }
}
