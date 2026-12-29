using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using Purgo.Core;
using Purgo.Models;
using Purgo.Services;
using Purgo.Views;

namespace Purgo.ViewModels;

public sealed class StoreAppsViewModel : PageViewModel
{
    private string _search = "";
    private bool _showSystem;
    private bool _isLoading;
    private StoreApp? _selected;
    private string _summary = "";

    public ObservableCollection<StoreApp> Items { get; } = new();
    public ICollectionView View { get; }

    public StoreAppsViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is StoreApp a && (_showSystem || !a.IsSystem) &&
                           (string.IsNullOrWhiteSpace(_search) ||
                            a.DisplayName.Contains(_search, StringComparison.CurrentCultureIgnoreCase) ||
                            a.Publisher.Contains(_search, StringComparison.CurrentCultureIgnoreCase));
        RefreshCommand = new AsyncCommand(SafeLoadAsync);
        UninstallCommand = new AsyncCommand(UninstallAsync, () => Targets().Count > 0);
        OpenFolderCommand = new RelayCommand(() => Proc.OpenFolder(Selected?.InstallLocation), () => Selected != null);
    }

    public ICommand RefreshCommand { get; }
    public ICommand UninstallCommand { get; }
    public ICommand OpenFolderCommand { get; }

    public string Search { get => _search; set { if (Set(ref _search, value)) View.Refresh(); } }
    public bool ShowSystem { get => _showSystem; set { if (Set(ref _showSystem, value)) { View.Refresh(); UpdateSummary(); } } }
    public bool RemoveProvisioned
    {
        get => SettingsStore.Current.RemoveProvisionedStoreApps;
        set
        {
            if (SettingsStore.Current.RemoveProvisionedStoreApps == value) return;
            SettingsStore.Current.RemoveProvisionedStoreApps = value;
            SettingsStore.Save();
            OnPropertyChanged();
        }
    }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public StoreApp? Selected { get => _selected; set => Set(ref _selected, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    protected override async Task LoadAsync()
    {
        IsLoading = true;
        Summary = L.T("Reading app packages…");
        var list = await Task.Run(StoreAppService.LoadAsync);
        Items.Clear();
        foreach (var a in list) Items.Add(a);
        IsLoading = false;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int visible = View.Cast<object>().Count();
        int system = Items.Count(a => a.IsSystem);
        Summary = L.F("{0} shown", Format.Count(visible, "app")) + (!_showSystem && system > 0 ? L.F(" · {0} system apps hidden", system) : "");
    }

    private List<StoreApp> Targets()
    {
        var list = Items.Where(a => a.IsChecked && !a.NonRemovable).ToList();
        if (list.Count == 0 && Selected is { NonRemovable: false } s) list.Add(s);
        return list;
    }

    private async Task UninstallAsync()
    {
        var targets = Targets();
        if (targets.Count == 0) return;
        if (targets.Any(t => t.IsSystem) && !Dialogs.Confirm("Remove system apps?",
                "Some selected apps ship with Windows. Removing them is supported, but other Windows features may depend on them.",
                "Remove anyway")) return;
        await MainViewModel.Instance.Programs.RunJob(UninstallJob.ForStoreApps(targets));
        await SafeLoadAsync();
    }
}

public sealed class ForcedViewModel : PageViewModel
{
    private string _name = "";
    private string _location = "";
    private string _publisher = "";
    private ScanMode _mode = ScanMode.Advanced;
    private bool _subscribed;

    public ForcedViewModel()
    {
        BrowseFolderCommand = new RelayCommand(BrowseFolder);
        BrowseFileCommand = new RelayCommand(BrowseFile);
        ScanCommand = new AsyncCommand(ScanAsync, () => !string.IsNullOrWhiteSpace(Name) || Directory.Exists(Location));
        ScanBrokenCommand = new AsyncCommand(p => p is InstalledProgram prog ? ScanProgramAsync(prog) : Task.CompletedTask);
        ScanOrphansCommand = new AsyncCommand(() => MainViewModel.Instance.Programs.RunJob(UninstallJob.ForOrphans()));
    }

    public ICommand BrowseFolderCommand { get; }
    public ICommand BrowseFileCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand ScanBrokenCommand { get; }
    public ICommand ScanOrphansCommand { get; }

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Location { get => _location; set => Set(ref _location, value); }
    public string Publisher { get => _publisher; set => Set(ref _publisher, value); }
    public ScanMode Mode { get => _mode; set => Set(ref _mode, value); }

    public IEnumerable<InstalledProgram> BrokenPrograms =>
        MainViewModel.Instance.Programs.Items.Where(p => p.UninstallerMissing).ToList();

    protected override Task LoadAsync()
    {
        // Guard against duplicate subscriptions (fixes memory leak on reload).
        if (!_subscribed)
        {
            _subscribed = true;
            MainViewModel.Instance.Programs.Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(BrokenPrograms));
        }
        OnPropertyChanged(nameof(BrokenPrograms));
        return Task.CompletedTask;
    }

    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog { Title = L.T("Select the program's installation folder") };
        if (dlg.ShowDialog() != true) return;
        Location = dlg.FolderName;
        if (string.IsNullOrWhiteSpace(Name)) Name = Path.GetFileName(dlg.FolderName);
    }

    private void BrowseFile()
    {
        var dlg = new OpenFileDialog { Title = L.T("Select the program's main executable"), Filter = L.T("Programs") + " (*.exe)|*.exe|" + L.T("All files") + " (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        UseExecutable(dlg.FileName);
    }

    public void UseExecutable(string path)
    {
        if (Directory.Exists(path))
        {
            Location = path;
            if (string.IsNullOrWhiteSpace(Name)) Name = Path.GetFileName(path);
            return;
        }
        Location = Path.GetDirectoryName(path) ?? "";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            Name = string.IsNullOrWhiteSpace(info.ProductName) ? Path.GetFileNameWithoutExtension(path) : info.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(info.CompanyName)) Publisher = info.CompanyName.Trim();
        }
        catch { Name = Path.GetFileNameWithoutExtension(path); }
    }

    private async Task ScanAsync()
    {
        if (!string.IsNullOrWhiteSpace(Location) && LeftoverScanner.IsProtectedDirectory(Location))
        {
            Dialogs.Error("This folder is a system or shared location and cannot be used as a program folder.", "Protected folder");
            return;
        }
        var target = new ScanTarget { Name = string.IsNullOrWhiteSpace(Name) ? Path.GetFileName(Location) : Name.Trim(), Publisher = Publisher };
        if (!string.IsNullOrWhiteSpace(Location)) target.AddPath(Location);
        var job = UninstallJob.ForForced(target, target.Name, null, Mode);
        await MainViewModel.Instance.Programs.RunJob(job);
    }

    private Task ScanProgramAsync(InstalledProgram p) =>
        MainViewModel.Instance.Programs.RunJob(UninstallJob.ForForced(ScanTarget.FromProgram(p), p.Name, p.Icon));
}

public enum TraceState { Idle, Recording, Monitoring, Analyzing }

public sealed class TracesViewModel : PageViewModel
{
    private TraceState _state;
    private string _newName = "";
    private string _installerPath = "";
    private string _status = "";
    private TraceRecord? _selected;
    private TraceService.Snapshot? _before;
    private CancellationTokenSource? _cts;

    public ObservableCollection<TraceRecord> Traces { get; } = new();
    public ObservableCollection<LeftoverItem> SelectedItems { get; } = new();

    public TracesViewModel()
    {
        BrowseInstallerCommand = new RelayCommand(BrowseInstaller, () => State == TraceState.Idle);
        StartCommand = new AsyncCommand(StartAsync, () => State == TraceState.Idle);
        FinishCommand = new AsyncCommand(FinishAsync, () => State == TraceState.Monitoring);
        CancelCommand = new RelayCommand(Cancel, () => State != TraceState.Idle);
        UninstallCommand = new AsyncCommand(UninstallAsync, () => Selected != null && State == TraceState.Idle);
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        RefreshCommand = new AsyncCommand(SafeLoadAsync);
    }

    public ICommand BrowseInstallerCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand FinishCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand UninstallCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand RefreshCommand { get; }

    public TraceState State
    {
        get => _state;
        private set { if (Set(ref _state, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    public string NewName { get => _newName; set => Set(ref _newName, value); }
    public string InstallerPath { get => _installerPath; set => Set(ref _installerPath, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }

    public TraceRecord? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            SelectedItems.Clear();
            if (value == null) return;
            foreach (var t in value.Items.Take(2000))
                SelectedItems.Add(new LeftoverItem { Kind = t.Kind, Path = t.Path, ValueName = t.ValueName });
        }
    }

    protected override Task LoadAsync()
    {
        var id = Selected?.Id;
        Traces.Clear();
        foreach (var t in TraceService.List()) Traces.Add(t);
        Selected = Traces.FirstOrDefault(t => t.Id == id) ?? Traces.FirstOrDefault();
        return Task.CompletedTask;
    }

    private void BrowseInstaller()
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("Choose an installer to launch (optional)"),
            Filter = L.T("Installers") + " (*.exe;*.msi)|*.exe;*.msi|" + L.T("All files") + " (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        InstallerPath = dlg.FileName;
        if (string.IsNullOrWhiteSpace(NewName))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(dlg.FileName);
                NewName = string.IsNullOrWhiteSpace(info.ProductName)
                    ? Path.GetFileNameWithoutExtension(dlg.FileName)
                    : info.ProductName.Trim();
            }
            catch { NewName = Path.GetFileNameWithoutExtension(dlg.FileName); }
        }
    }

    private async Task StartAsync()
    {
        if (string.IsNullOrWhiteSpace(NewName))
        {
            Dialogs.Info("Name the trace first", "Enter the name of the program you are about to install, so you can find this trace later.");
            return;
        }
        _cts = new CancellationTokenSource();
        State = TraceState.Recording;
        try
        {
            _before = await Task.Run(() => TraceService.Take(s => Status = s, _cts.Token));
            State = TraceState.Monitoring;
            Status = "";

            if (!string.IsNullOrWhiteSpace(InstallerPath) && File.Exists(InstallerPath))
            {
                try { Process.Start(new ProcessStartInfo(InstallerPath) { UseShellExecute = true }); }
                catch (Exception ex) { Dialogs.Error(ex.Message, "Could not launch installer"); }
            }
        }
        catch (OperationCanceledException) { State = TraceState.Idle; }
    }

    private async Task FinishAsync()
    {
        if (_before == null) return;
        _cts = new CancellationTokenSource();
        State = TraceState.Analyzing;
        try
        {
            var before = _before;
            var record = await Task.Run(() =>
            {
                var after = TraceService.Take(s => Status = s, _cts.Token);
                Status = L.T("Comparing");
                return TraceService.Diff(NewName.Trim(), before, after);
            });
            _before = null;
            State = TraceState.Idle;
            if (record.Items.Count == 0)
            {
                Dialogs.Info("No changes found", "Nothing was added to the monitored locations while the trace was running.");
                return;
            }
            TraceService.Save(record);
            NewName = "";
            InstallerPath = "";
            await LoadAsync();
            Selected = Traces.FirstOrDefault(t => t.Id == record.Id);
            Dialogs.Info("Trace saved",
                L.F("{0}, {1}", Format.Count(record.FileCount, "file item"), Format.Count(record.RegistryCount, "registry item")) +
                (record.ProgramName != null ? L.F(" and the uninstall entry of {0}", record.ProgramName) : "") + L.T(" were recorded."),
                DialogKind.Success);
        }
        catch (OperationCanceledException) { State = TraceState.Idle; }
    }

    private void Cancel()
    {
        _cts?.Cancel();
        _before = null;
        State = TraceState.Idle;
        Status = "";
    }

    private async Task UninstallAsync()
    {
        if (Selected == null) return;
        await MainViewModel.Instance.Programs.RunJob(UninstallJob.ForTrace(Selected));
    }

    private void Delete()
    {
        if (Selected == null) return;
        if (!Dialogs.Confirm(L.F("Delete the trace \"{0}\"?", Selected.Name), "Only the recorded log is deleted. Nothing on the system changes.", "Delete trace"))
            return;
        TraceService.Delete(Selected);
        _ = LoadAsync();
    }
}
