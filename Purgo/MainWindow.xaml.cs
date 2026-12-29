using System.Windows;
using System.Windows.Interop;
using Purgo.Native;
using Purgo.Services;

namespace Purgo;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        FlowDirection = Core.L.Flow;
        StateChanged += (_, _) => UpdateMaximizedLayout();
        SourceInitialized += (_, _) =>
        {
            bool light = SettingsStore.Current.Theme == "Light" ||
                         (SettingsStore.Current.Theme == "System" && SettingsStore.SystemUsesLightTheme());
            ApplyFrameTheme(!light);
        };
    }

    /// <summary>Keeps the native frame (resize borders, rounded corners on Windows 11) in step with the theme.</summary>
    public void ApplyFrameTheme(bool dark)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int useDark = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        int round = 2;
        NativeMethods.DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    private void UpdateMaximizedLayout()
    {
        // A maximized chromeless window overhangs the screen by the resize border.
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
