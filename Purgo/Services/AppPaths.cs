using System.Security.Principal;

namespace Purgo.Services;

public static class AppPaths
{
    public static string DataDir { get; } = Ensure(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Purgo"));

    public static string Backups { get; } = Ensure(Path.Combine(DataDir, "Backups"));
    public static string Traces { get; } = Ensure(Path.Combine(DataDir, "Traces"));
    public static string SettingsFile { get; } = Path.Combine(DataDir, "settings.json");
    public static string HistoryFile { get; } = Path.Combine(DataDir, "history.json");
    public static string LogFile { get; } = Path.Combine(DataDir, "purgo.log");

    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent())
        .IsInRole(WindowsBuiltInRole.Administrator);

    public static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static string ProgramFilesX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string LocalLow => Path.Combine(Path.GetDirectoryName(Local)!, "LocalLow");
    public static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string StartMenuPrograms => Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public static string CommonStartMenuPrograms => Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static string CommonDesktop => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    public static string Startup => Environment.GetFolderPath(Environment.SpecialFolder.Startup);
    public static string CommonStartup => Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
    public static string Temp => Path.GetTempPath().TrimEnd('\\');

    private static string Ensure(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { /* read-only environments */ }
        return dir;
    }

    public static void Log(string message)
    {
        try { File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}"); }
        catch { /* logging must never break the app */ }
    }
}
