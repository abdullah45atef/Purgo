using System.Windows;
using System.Windows.Threading;
using Purgo.Core;
using Purgo.Services;
using Purgo.ViewModels;
using Purgo.Views;

namespace Purgo;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        SettingsStore.Load();
        L.Init(SettingsStore.Current.Language);
        // Data cells (names, versions, paths) stay left-to-right but align to the reading edge.
        Resources["Data.Alignment"] = L.PathAlignment;
        ApplyTheme(SettingsStore.Current.Theme);

        // "Purgo.exe --page junk" opens straight on a page (used by shortcuts).
        int pageArg = Array.IndexOf(e.Args, "--page");
        if (pageArg >= 0 && pageArg + 1 < e.Args.Length) MainViewModel.Instance.Navigate(e.Args[pageArg + 1].ToLowerInvariant());

        var window = new MainWindow { DataContext = MainViewModel.Instance };
        MainWindow = window;
        Exit += (_, _) => MainViewModel.Instance.Monitor.Dispose();
        window.Show();
    }

    private static bool _showingError;

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppPaths.Log("Unhandled: " + e.Exception);
        e.Handled = true;
        // The error may come from inside a layout pass; opening a modal dialog right there
        // re-enters layout and kills the process. Show it once things have settled.
        if (_showingError) return;
        _showingError = true;
        Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            try { Dialogs.Error(e.Exception.Message); }
            catch (Exception ex) { AppPaths.Log("Error dialog failed: " + ex.Message); }
            finally { _showingError = false; }
        });
    }

    public static void ApplyTheme(string theme)
    {
        bool light = theme == "Light" || (theme == "System" && SettingsStore.SystemUsesLightTheme());
        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Purgo;component/Themes/{(light ? "Light" : "Dark")}.xaml")
        };
        Current.Resources.MergedDictionaries[0] = dict;
        foreach (Window w in Current.Windows)
            if (w is MainWindow mw) mw.ApplyFrameTheme(!light);
    }

    /// <summary>Starts a fresh copy (inheriting elevation, so no UAC prompt) and closes this one.</summary>
    public static void Restart(string? page = null)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, page != null ? "--page " + page : "") { UseShellExecute = false });
        Current.Shutdown();
    }
}
