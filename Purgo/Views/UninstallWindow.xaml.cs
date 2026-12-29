using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Purgo.ViewModels;

namespace Purgo.Views;

public partial class UninstallWindow : Window
{
    public UninstallWindow()
    {
        InitializeComponent();
        FlowDirection = Core.L.Flow;
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not UninstallViewModel vm) return;
            vm.CloseRequested += Close;
            // Scroll after the list has processed the new line; scrolling inside the
            // CollectionChanged event forces a layout pass on a stale item generator and crashes WPF.
            ((INotifyCollectionChanged)vm.Log).CollectionChanged += (_, _) =>
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
                });
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Leaving mid-run would orphan the uninstaller or a half-finished deletion.
        if (DataContext is UninstallViewModel { IsBusy: true }) e.Cancel = true;
        base.OnClosing(e);
    }
}
