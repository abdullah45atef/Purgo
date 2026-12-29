using System.Windows;
using System.Windows.Controls;
using Purgo.ViewModels;

namespace Purgo.Views;

public partial class StoreAppsView : UserControl
{
    public StoreAppsView() => InitializeComponent();
}

public partial class TracesView : UserControl
{
    public TracesView() => InitializeComponent();
}

public partial class StartupView : UserControl
{
    public StartupView() => InitializeComponent();
}

public partial class JunkView : UserControl
{
    public JunkView() => InitializeComponent();
}

public partial class ExtensionsView : UserControl
{
    public ExtensionsView() => InitializeComponent();
}

public partial class BackupsView : UserControl
{
    public BackupsView() => InitializeComponent();
}

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();
}

public partial class ForcedView : UserControl
{
    public ForcedView() => InitializeComponent();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths && DataContext is ForcedViewModel vm)
            vm.UseExecutable(paths[0]);
    }
}

public partial class ShredderView : UserControl
{
    public ShredderView() => InitializeComponent();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && DataContext is ShredderViewModel vm)
            vm.AddPaths(paths);
    }
}
