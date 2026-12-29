using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Purgo.Services;

public enum ScanMode { Safe, Moderate, Advanced }

public sealed class AppSettings
{
    public string Theme { get; set; } = "Dark";
    public string Language { get; set; } =
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
    public ScanMode DefaultScanMode { get; set; } = ScanMode.Moderate;
    public bool CreateRestorePoint { get; set; } = true;
    public bool RecycleFiles { get; set; } = true;
    public bool ShowSystemComponents { get; set; }
    public bool ShowUpdates { get; set; }
    public bool ConfirmDeletion { get; set; } = true;
    public bool AutoCloseRunningApps { get; set; } = true;
    public bool RemoveProvisionedStoreApps { get; set; }
    public bool EnableUninstallMonitor { get; set; }
    public List<string> Exclusions { get; set; } = new();
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Options) ?? new();
            Current.Exclusions ??= new();
        }
        catch { Current = new(); }
    }

    public static void Save()
    {
        try { File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Current, Options)); }
        catch (Exception ex) { AppPaths.Log("Settings save failed: " + ex.Message); }
    }

    public static bool IsExcluded(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Current.Exclusions.Count == 0) return false;
        foreach (var ex in Current.Exclusions)
        {
            if (string.IsNullOrWhiteSpace(ex)) continue;
            string trim = ex.Trim().TrimEnd('\\');
            if (value.Equals(trim, StringComparison.OrdinalIgnoreCase)) return true;
            if (Path.IsPathRooted(trim) && value.StartsWith(trim + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (!Path.IsPathRooted(trim) && trim.Length >= 3 && value.Contains(trim, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static bool SystemUsesLightTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 1;
    }
}
