using System.Text.Json;
using System.Text.Json.Nodes;
using Purgo.Models;

namespace Purgo.Services;

public static class BrowserExtensions
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static readonly (string Browser, string UserData, string Process, bool InRoaming)[] Chromium =
    {
        ("Chrome", @"Google\Chrome\User Data", "chrome", false),
        ("Edge", @"Microsoft\Edge\User Data", "msedge", false),
        ("Brave", @"BraveSoftware\Brave-Browser\User Data", "brave", false),
        ("Vivaldi", @"Vivaldi\User Data", "vivaldi", false),
        ("Opera", @"Opera Software\Opera Stable", "opera", true),
        ("Opera GX", @"Opera Software\Opera GX Stable", "opera", true),
    };

    private static readonly (string Browser, string ProfilesRel, string Process)[] Gecko =
    {
        ("Firefox", @"Mozilla\Firefox\Profiles", "firefox"),
        ("LibreWolf", @"librewolf\Profiles", "librewolf"),
        ("Waterfox", @"Waterfox\Profiles", "waterfox"),
        ("Floorp", @"Floorp\Profiles", "floorp"),
        ("Zen", @"zen\Profiles", "zen"),
    };

    public static List<ExtensionItem> Load()
    {
        var list = new List<ExtensionItem>();
        foreach (var (browser, rel, process, inRoaming) in Chromium)
        {
            string baseDir = Path.Combine(inRoaming ? AppPaths.Roaming : AppPaths.Local, rel);
            if (!Directory.Exists(baseDir)) continue;

            if (File.Exists(Path.Combine(baseDir, "Preferences")))
            {
                list.AddRange(ReadChromiumProfile(browser, process, baseDir));
            }
            else
            {
                foreach (var profileDir in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(baseDir)))
                {
                    if (!File.Exists(Path.Combine(profileDir, "Preferences"))) continue;
                    list.AddRange(ReadChromiumProfile(browser, process, profileDir));
                }
            }
        }

        foreach (var (browser, rel, process) in Gecko)
            list.AddRange(ReadGecko(browser, rel, process));

        return list.OrderBy(e => e.Browser).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string ProfileName(string profileDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDir, "Preferences")), Lenient);
            if (doc.RootElement.TryGetProperty("profile", out var p) && p.TryGetProperty("name", out var n))
                return n.GetString() ?? Path.GetFileName(profileDir);
        }
        catch { }
        return Path.GetFileName(profileDir);
    }

    private static IEnumerable<ExtensionItem> ReadChromiumProfile(string browser, string process, string profileDir)
    {
        string extDir = Path.Combine(profileDir, "Extensions");
        if (!Directory.Exists(extDir)) yield break;
        string profile = ProfileName(profileDir);

        foreach (var idDir in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(extDir)))
        {
            string id = Path.GetFileName(idDir);
            if (id.Equals("Temp", StringComparison.OrdinalIgnoreCase)) continue;
            var versionDir = ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(idDir)).OrderByDescending(d => d).FirstOrDefault();
            if (versionDir == null) continue;
            string manifest = Path.Combine(versionDir, "manifest.json");
            if (!File.Exists(manifest)) continue;

            ExtensionItem? item = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest), Lenient);
                var root = doc.RootElement;
                string name = Localize(root, versionDir, Str(root, "name")) ?? id;
                string desc = Localize(root, versionDir, Str(root, "description")) ?? "";
                if (root.TryGetProperty("theme", out _) && name.Length == 0) continue;
                item = new ExtensionItem
                {
                    Browser = browser,
                    Profile = profile,
                    ProfileDir = profileDir,
                    Id = id,
                    Name = name,
                    Version = Str(root, "version") ?? "",
                    Description = desc,
                    Path = idDir,
                    ProcessName = process,
                    Icon = LoadIcon(root, versionDir),
                };
            }
            catch { }
            if (item != null) yield return item;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Localize(JsonElement manifest, string dir, string? value)
    {
        if (value == null || !value.StartsWith("__MSG_") || !value.EndsWith("__")) return value;
        string key = value[6..^2];
        var locales = new List<string>();
        if (Str(manifest, "default_locale") is { } def) locales.Add(def);
        locales.AddRange(new[] { "en", "en_US", "en_GB" });
        foreach (var loc in locales.Distinct())
        {
            string file = Path.Combine(dir, "_locales", loc, "messages.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), Lenient);
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && Str(prop.Value, "message") is { } msg)
                        return msg;
            }
            catch { }
        }
        return null;
    }

    private static System.Windows.Media.ImageSource? LoadIcon(JsonElement manifest, string dir)
    {
        if (!manifest.TryGetProperty("icons", out var icons) || icons.ValueKind != JsonValueKind.Object) return null;
        var best = icons.EnumerateObject()
            .Select(p => (Size: int.TryParse(p.Name, out var s) ? s : 0, Path: p.Value.GetString()))
            .Where(x => x.Path != null)
            .OrderBy(x => Math.Abs(x.Size - 48)).FirstOrDefault();
        if (best.Path == null) return null;
        string file = Path.Combine(dir, best.Path.TrimStart('/'));
        return File.Exists(file) ? IconLoader.FromImageFile(file, 48) : null;
    }

    private static IEnumerable<ExtensionItem> ReadGecko(string browser, string rel, string process)
    {
        string profiles = Path.Combine(AppPaths.Roaming, rel);
        if (!Directory.Exists(profiles)) yield break;
        foreach (var profileDir in ShellOps.SafeEnumerate(() => Directory.EnumerateDirectories(profiles)))
        {
            string file = Path.Combine(profileDir, "extensions.json");
            if (!File.Exists(file)) continue;
            var found = new List<ExtensionItem>();
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), Lenient);
                if (!doc.RootElement.TryGetProperty("addons", out var addons)) continue;
                foreach (var a in addons.EnumerateArray())
                {
                    if (Str(a, "type") != "extension" || Str(a, "location") != "app-profile") continue;
                    string id = Str(a, "id") ?? "";
                    string name = id;
                    string desc = "";
                    if (a.TryGetProperty("defaultLocale", out var dl))
                    {
                        name = Str(dl, "name") ?? id;
                        desc = Str(dl, "description") ?? "";
                    }
                    found.Add(new ExtensionItem
                    {
                        Browser = browser,
                        Profile = Path.GetFileName(profileDir).Split('.').Last(),
                        ProfileDir = profileDir,
                        Id = id,
                        Name = name,
                        Version = Str(a, "version") ?? "",
                        Description = desc,
                        Path = Str(a, "path") ?? Path.Combine(profileDir, "extensions", id + ".xpi"),
                        IsFirefox = true,
                        ProcessName = process,
                    });
                }
            }
            catch { }
            foreach (var f in found) yield return f;
        }
    }

    public static void Remove(ExtensionItem item, BackupSession session)
    {
        if (item.IsFirefox)
        {
            string json = Path.Combine(item.ProfileDir, "extensions.json");
            if (File.Exists(json))
            {
                BackupFile(json, session);
                var root = JsonNode.Parse(File.ReadAllText(json));
                if (root?["addons"] is JsonArray arr)
                {
                    foreach (var node in arr.Where(n => n?["id"]?.GetValue<string>() == item.Id).ToList()) arr.Remove(node);
                    File.WriteAllText(json, root.ToJsonString());
                }
            }
            if (File.Exists(item.Path) && !ShellOps.Recycle(item.Path)) File.Delete(item.Path);
            session.Entries.Add(new BackupEntry { Kind = LeftoverKind.File, Path = item.Path, Note = item.Browser + " extension " + item.Name });
            return;
        }

        // Edit Preferences (NOT Secure Preferences, whose HMAC super_mac would be invalidated and trigger a profile settings reset!).
        string prefs = Path.Combine(item.ProfileDir, "Preferences");
        if (File.Exists(prefs))
        {
            BackupFile(prefs, session);
            var root = JsonNode.Parse(File.ReadAllText(prefs));
            bool changed = false;
            if (root?["extensions"]?["settings"] is JsonObject settings && settings.Remove(item.Id)) changed = true;
            if (root?["extensions"]?["pinned_extensions"] is JsonArray pinned)
                foreach (var n in pinned.Where(n => n?.GetValue<string>() == item.Id).ToList()) { pinned.Remove(n); changed = true; }
            if (changed) File.WriteAllText(prefs, root!.ToJsonString());
        }

        // Remove any registry-sideloaded external extension keys so the browser doesn't reinstall it.
        foreach (var regRoot in new[]
                 {
                     @"HKEY_CURRENT_USER\Software\Google\Chrome\Extensions\",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Google\Chrome\Extensions\",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Google\Chrome\Extensions\",
                     @"HKEY_CURRENT_USER\Software\Microsoft\Edge\Extensions\",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Edge\Extensions\",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Edge\Extensions\",
                 })
        {
            string extKey = regRoot + item.Id;
            if (Reg.KeyExists(extKey))
            {
                string regFile = $"r{session.Entries.Count + 1:000}.reg";
                RegExport.ExportKey(extKey, Path.Combine(session.Folder, regFile));
                Reg.DeleteKey(extKey);
                session.Entries.Add(new BackupEntry { Kind = LeftoverKind.RegistryKey, Path = extKey, File = regFile });
            }
        }

        foreach (var dir in new[]
                 {
                     item.Path,
                     Path.Combine(item.ProfileDir, "Local Extension Settings", item.Id),
                     Path.Combine(item.ProfileDir, "Sync Extension Settings", item.Id),
                     Path.Combine(item.ProfileDir, "IndexedDB", $"chrome-extension_{item.Id}_0.indexeddb.leveldb"),
                 })
        {
            if (!Directory.Exists(dir)) continue;
            if (!ShellOps.Recycle(dir)) ShellOps.DeletePermanently(dir);
            session.Entries.Add(new BackupEntry { Kind = LeftoverKind.Folder, Path = dir, Note = "Moved to the Recycle Bin" });
        }
    }

    private static void BackupFile(string file, BackupSession session)
    {
        string name = $"f{session.Entries.Count + 1:000}_{Path.GetFileName(file).Replace(' ', '_')}";
        File.Copy(file, Path.Combine(session.Folder, name), true);
        session.Entries.Add(new BackupEntry { Kind = LeftoverKind.FileBackup, Path = file, File = name, Note = "Restorable file backup" });
    }
}
