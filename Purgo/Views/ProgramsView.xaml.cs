using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Purgo.Native;
using Purgo.Services;
using Purgo.ViewModels;

namespace Purgo.Views;

public partial class ProgramsView : UserControl
{
    private bool _hunting;

    public ProgramsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateDetailsVisibility();
    }

    private ProgramsViewModel? Vm => DataContext as ProgramsViewModel;

    private void UpdateDetailsVisibility()
    {
        bool show = ActualWidth >= 980;
        DetailsPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailsColumn.Width = show ? new GridLength(320) : new GridLength(0);
        GapColumn.Width = show ? new GridLength(16) : new GridLength(0);
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<DataGridRow>(d) != null &&
            Vm?.UninstallCommand.CanExecute(null) == true)
            Vm.UninstallCommand.Execute(null);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Table.SelectedItem != null) Table.ScrollIntoView(Table.SelectedItem);
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        MoreButton.ContextMenu.DataContext = DataContext;
        MoreButton.ContextMenu.IsOpen = true;
    }

    // ── Hunter mode ──────────────────────────────────────────────────────

    private void OnHunterEnter(object sender, MouseEventArgs e) => Hunter.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");

    private void OnHunterLeave(object sender, MouseEventArgs e)
    {
        if (!_hunting) Hunter.Background = Brushes.Transparent;
    }

    private void OnHunterDown(object sender, MouseButtonEventArgs e)
    {
        _hunting = true;
        HunterGlyph.Opacity = 0.25;
        Hunter.CaptureMouse();
        e.Handled = true;
    }

    private void OnHunterUp(object sender, MouseButtonEventArgs e)
    {
        if (!_hunting) return;
        _hunting = false;
        Hunter.ReleaseMouseCapture();
        HunterGlyph.Opacity = 1;
        Hunter.Background = Brushes.Transparent;

        if (!NativeMethods.GetCursorPos(out var pt)) return;
        var hwnd = NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(pt), NativeMethods.GA_ROOT);
        if (hwnd == IntPtr.Zero) return;
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return;

        string? path = Proc.ImagePath(pid);
        if (path == null)
        {
            Dialogs.Error("Windows did not reveal which program owns that window.", "Hunter mode");
            return;
        }
        if (path.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            Dialogs.Info("That is Windows Explorer", "Drop the target on a program's own window or tray icon.");
            return;
        }
        Vm?.Hunt(path);
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var d = child; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }
}
