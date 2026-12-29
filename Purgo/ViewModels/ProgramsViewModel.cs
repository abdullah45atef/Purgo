using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using Purgo.Core;
using Purgo.Models;
using Purgo.Services;
using Purgo.Views;

namespace Purgo.ViewModels;

public sealed class ProgramsViewModel : PageViewModel
{
    private string _search = "";
    private string _filter = "all";
    private InstalledProgram? _selected;
    private bool _isLoading;
    private string _summary = L.T("Reading installed programs…");
    private int _checkedCount;
    private CancellationTokenSource? _detailsCts;

    public ObservableCollection<InstalledProgram> Items { get; } = new();
    public ICollectionView View { get; }

    public ProgramsViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => Matches((InstalledProgram)o);

        RefreshCommand = new AsyncCommand(SafeLoadAsync);
        UninstallCommand = new AsyncCommand(() => UninstallAsync(quiet: false), () => Targets().Count > 0);
        QuickUninstallCommand = new AsyncCommand(() => UninstallAsync(quiet: true), () => Targets().Count > 0);
        ForcedCommand = new AsyncCommand(ForcedAsync, () => Selected != null);
        ScanOrphansCommand = new AsyncCommand(() => RunJob(UninstallJob.ForOrphans()));
        AddExclusionCommand = new RelayCommand(AddExclusion, () => Selected != null);
        OpenFolderCommand = new RelayCommand(() => Proc.OpenFolder(Selected?.InstallLocation),
            () => Selected?.InstallLocation is { } l && Directory.Exists(l));
        OpenRegistryCommand = new RelayCommand(() => Reg.OpenInRegedit(Selected!.RegistryKey), () => Selected != null);
        SearchOnlineCommand = new RelayCommand(() => Proc.OpenUrl("https://www.bing.com/search?q=" + Uri.EscapeDataString(Selected!.Name)),
            () => Selected != null);
        OpenWebsiteCommand = new RelayCommand(() => Proc.OpenUrl(Selected!.WebLink!), () => Selected?.WebLink != null);
        CopyNameCommand = new RelayCommand(() => Clipboard.SetText(Selected!.Name), () => Selected != null);
        ModifyCommand = new RelayCommand(Modify, () => Selected?.ModifyPath != null);
        ExportCsvCommand = new RelayCommand(() => Export("csv"));
        ExportHtmlCommand = new RelayCommand(() => Export("html"));
        ClearChecksCommand = new RelayCommand(() => { foreach (var p in Items) p.IsChecked = false; }, () => CheckedCount > 0);
    }

    public ICommand RefreshCommand { get; }
    public ICommand UninstallCommand { get; }
    public ICommand QuickUninstallCommand { get; }
    public ICommand ForcedCommand { get; }
    public ICommand ScanOrphansCommand { get; }
    public ICommand AddExclusionCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand OpenRegistryCommand { get; }
    public ICommand SearchOnlineCommand { get; }
    public ICommand OpenWebsiteCommand { get; }
    public ICommand CopyNameCommand { get; }
    public ICommand ModifyCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ExportHtmlCommand { get; }
    public ICommand ClearChecksCommand { get; }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) { View.Refresh(); OnPropertyChanged(nameof(AllChecked)); } }
    }

    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) { View.Refresh(); OnPropertyChanged(nameof(AllChecked)); } }
    }

    public InstalledProgram? Selected { get => _selected; set => Set(ref _selected, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    public int CheckedCount
    {
        get => _checkedCount;
        private set { if (Set(ref _checkedCount, value)) OnPropertyChanged(nameof(UninstallLabel)); }
    }

    public string UninstallLabel => CheckedCount > 1 ? L.F("Uninstall {0}", CheckedCount) : L.T("Uninstall");

    public int RecentCount => Items.Count(p => p.InstallDate is { } d && (DateTime.Now - d).TotalDays <= 30);
    public int LargeCount => Items.Count(p => p.SizeBytes >= 1L << 30);
    public int BrokenCount => Items.Count(p => p.UninstallerMissing);

    public bool? AllChecked
    {
        get
        {
            var visible = View.Cast<InstalledProgram>().ToList();
            if (visible.Count == 0) return false;
            int n = visible.Count(p => p.IsChecked);
            return n == 0 ? false : n == visible.Count ? true : null;
        }
        set
        {
            bool target = value == true;
            foreach (var p in View.Cast<InstalledProgram>()) p.IsChecked = target;
            OnPropertyChanged();
        }
    }

    private bool Matches(InstalledProgram p)
    {
        bool filter = _filter switch
        {
            "recent" => p.InstallDate is { } d && (DateTime.Now - d).TotalDays <= 30,
            "large" => p.SizeBytes >= 1L << 30,
            "broken" => p.UninstallerMissing,
            _ => true
        };
        if (!filter) return false;
        if (string.IsNullOrWhiteSpace(_search)) return true;
        return p.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase) ||
               p.Publisher.Contains(_search, StringComparison.CurrentCultureIgnoreCase);
    }

    protected override async Task LoadAsync()
    {
        _detailsCts?.Cancel();
        _detailsCts = new CancellationTokenSource();
        var ct = _detailsCts.Token;

        IsLoading = true;
        string? selectedKey = Selected?.RegistryKey;
        var s = SettingsStore.Current;
        var list = await Task.Run(() => ProgramInventory.Load(s.ShowSystemComponents, s.ShowUpdates));

        foreach (var p in Items) p.PropertyChanged -= OnItemChanged;
        Items.Clear();
        foreach (var p in list)
        {
            p.PropertyChanged += OnItemChanged;
            Items.Add(p);
        }
        Selected = Items.FirstOrDefault(p => p.RegistryKey == selectedKey);
        IsLoading = false;
        UpdateStats();
        _ = LoadDetailsAsync(list, ct);
    }

    private async Task LoadDetailsAsync(List<InstalledProgram> list, CancellationToken ct)
    {
        try
        {
            await Task.Run(() =>
            {
                Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, p =>
                {
                    ct.ThrowIfCancellationRequested();
                    p.Icon = IconLoader.FromSpec(p.DisplayIcon)
                             ?? IconFromMsi(p)
                             ?? IconFromFolder(p.InstallLocation);
                });
            }, ct);

            await Task.Run(() =>
            {
                Parallel.ForEach(list.Where(p => p.SizeBytes == 0 && p.InstallLocation != null && Directory.Exists(p.InstallLocation)),
                    new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                    p =>
                    {
                        ct.ThrowIfCancellationRequested();
                        p.SizeBytes = ShellOps.DirectorySize(p.InstallLocation!);
                    });
            }, ct);

            if (!ct.IsCancellationRequested) UpdateStats();
        }
        catch (OperationCanceledException) { }
    }

    private static System.Windows.Media.ImageSource? IconFromMsi(InstalledProgram p)
    {
        var packed = LeftoverScanner.PackGuid(p.ProductCode);
        if (packed == null) return null;
        return IconLoader.FromSpec(Reg.GetString(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\Products\" + packed, "ProductIcon"));
    }

    private static System.Windows.Media.ImageSource? IconFromFolder(string? folder)
    {
        if (folder == null || !Directory.Exists(folder)) return null;
        try
        {
            var exe = Directory.EnumerateFiles(folder, "*.exe")
                .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
            return exe == null ? null : IconLoader.FromSpec(exe);
        }
        catch { return null; }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(InstalledProgram.IsChecked)) return;
        CheckedCount = Items.Count(p => p.IsChecked);
        OnPropertyChanged(nameof(AllChecked));
    }

    private void UpdateStats()
    {
        long total = Items.Sum(p => p.SizeBytes);
        Summary = L.F("{0} installed · {1} on disk", Format.Count(Items.Count, "program"), Format.Size(total));
        CheckedCount = Items.Count(p => p.IsChecked);
        OnPropertyChanged(nameof(RecentCount));
        OnPropertyChanged(nameof(LargeCount));
        OnPropertyChanged(nameof(BrokenCount));
    }

    private List<InstalledProgram> Targets()
    {
        var checkedItems = Items.Where(p => p.IsChecked).ToList();
        if (checkedItems.Count > 0) return checkedItems;
        return Selected != null ? new() { Selected } : new();
    }

    private async Task UninstallAsync(bool quiet)
    {
        var targets = Targets();
        if (targets.Count == 0) return;

        if (quiet)
        {
            int silent = targets.Count(t => t.CanRunQuiet);
            string msg = L.F("Uninstallers will run without prompts where the installer supports it ({0} of {1}). The others will show their usual uninstall window. Leftovers are scanned afterwards so you can review them.", silent, targets.Count);
            if (!Dialogs.Confirm(targets.Count == 1 ? L.F("Quick uninstall {0}?", targets[0].Name) : L.F("Quick uninstall {0}?", Format.Count(targets.Count, "program")),
                    msg, "Uninstall")) return;
        }

        await RunJob(UninstallJob.ForPrograms(targets, quiet));
    }

    private async Task ForcedAsync()
    {
        if (Selected == null) return;
        await RunJob(UninstallJob.ForForced(ScanTarget.FromProgram(Selected), Selected.Name, Selected.Icon));
    }

    private void AddExclusion()
    {
        if (Selected == null) return;
        MainViewModel.Instance.Settings.AddExclusionItem(Selected.Name);
        Dialogs.Info("Added to exclusions",
            L.F("\"{0}\" will be skipped during leftover scans. You can manage exclusions in Settings.", Selected.Name),
            DialogKind.Success);
    }

    private void Modify()
    {
        try
        {
            var (file, args) = CommandLine.Split(Selected!.ModifyPath!);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }

    public async Task RunJob(UninstallJob job)
    {
        var vm = new UninstallViewModel(job);
        var window = new UninstallWindow { Owner = Application.Current.MainWindow, DataContext = vm };
        window.ShowDialog();
        MainViewModel.Instance.Monitor.SetPaused(false);
        if (vm.ChangedSystem)
        {
            foreach (var p in Items) p.IsChecked = false;
            await SafeLoadAsync();
            MainViewModel.Instance.Backups.Invalidate();
        }
    }

    /// <summary>Hunter mode: a window was picked on screen; find the program that owns it.</summary>
    public async void Hunt(string exePath)
    {
        try
        {
            var owner = Items
                .Where(p => !string.IsNullOrEmpty(p.InstallLocation) &&
                            exePath.StartsWith(p.InstallLocation + "\\", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.InstallLocation!.Length)
                .FirstOrDefault()
                ?? Items.FirstOrDefault(p => ProgramInventory.IconPath(p.DisplayIcon)?.Equals(exePath, StringComparison.OrdinalIgnoreCase) == true);

            if (owner != null)
            {
                Search = "";
                Filter = "all";
                Selected = owner;
                return;
            }

            if (!Dialogs.Confirm("No installed program owns this window",
                    exePath + "\n\n" + L.T("Run a forced uninstall based on this file's folder?"), "Forced uninstall")) return;
            var target = new ScanTarget { Name = Path.GetFileNameWithoutExtension(exePath) };
            target.AddPath(Path.GetDirectoryName(exePath)!);
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(info.ProductName)) target.Name = info.ProductName.Trim();
                target.Publisher = info.CompanyName;
            }
            catch { }
            await RunJob(UninstallJob.ForForced(target, target.Name, IconLoader.FromSpec(exePath)));
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }

    private void Export(string kind)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"{L.T("Installed programs")} {DateTime.Now:yyyy-MM-dd}",
            Filter = kind == "csv" ? L.T("CSV file") + " (*.csv)|*.csv" : L.T("HTML report") + " (*.html)|*.html",
        };
        if (dlg.ShowDialog() != true) return;
        var visible = View.Cast<InstalledProgram>().ToList();
        if (kind == "csv") ExportService.ToCsv(visible, dlg.FileName);
        else ExportService.ToHtml(visible, dlg.FileName);
        Proc.OpenFolder(dlg.FileName);
    }
}
