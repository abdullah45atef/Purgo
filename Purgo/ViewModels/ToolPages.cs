using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Purgo.Core;
using Purgo.Models;
using Purgo.Services;
using Purgo.Views;

namespace Purgo.ViewModels;

public sealed class StartupViewModel : PageViewModel
{
    private StartupItem? _selected;
    private string _summary = "";

    public ObservableCollection<StartupItem> Items { get; } = new();

    public StartupViewModel()
    {
        RefreshCommand = new AsyncCommand(SafeLoadAsync);
        ToggleCommand = new RelayCommand(Toggle);
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        OpenLocationCommand = new RelayCommand(() =>
        {
            if (Selected?.TargetPath is { } t && File.Exists(t)) Proc.OpenFolder(t);
            else if (Selected?.ShortcutPath is { } s) Proc.OpenFolder(s);
            else if (Selected?.TaskPath is { } tp)
            {
                string full = Path.Combine(Environment.SystemDirectory, "Tasks") + tp;
                if (File.Exists(full)) Proc.OpenFolder(full);
            }
        }, () => Selected != null);
        OpenRegistryCommand = new RelayCommand(() => Reg.OpenInRegedit(Selected!.RunKey!), () => Selected?.RunKey != null);
    }

    public ICommand RefreshCommand { get; }
    public ICommand ToggleCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand OpenLocationCommand { get; }
    public ICommand OpenRegistryCommand { get; }

    public StartupItem? Selected { get => _selected; set => Set(ref _selected, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    protected override async Task LoadAsync()
    {
        var list = await Task.Run(() =>
        {
            var items = StartupService.Load();
            foreach (var i in items) i.Icon = i.TargetPath != null && File.Exists(i.TargetPath) ? IconLoader.FromSpec(i.TargetPath, 32) : null;
            return items;
        });
        Items.Clear();
        foreach (var i in list) Items.Add(i);
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int disabled = Items.Count(i => !i.Enabled);
        Summary = Format.Count(Items.Count, "entry", "entries") + (disabled > 0 ? L.F(" · {0} disabled", disabled) : "") +
                  L.T(" · changes apply at the next sign-in");
    }

    private void Toggle(object? parameter)
    {
        if (parameter is not StartupItem item) return;
        try { StartupService.SetEnabled(item, !item.Enabled); }
        catch (Exception ex) { Dialogs.Error(ex.Message, "Could not change the entry"); }
        UpdateSummary();
    }

    private void Delete()
    {
        if (Selected == null) return;
        if (!Dialogs.Confirm(L.F("Remove \"{0}\" from startup?", Selected.Name),
                "The entry is backed up first. To keep it but stop it from running, disable it instead.", "Remove", DialogKind.Danger))
            return;
        try
        {
            StartupService.Delete(Selected);
            Items.Remove(Selected);
            UpdateSummary();
            MainViewModel.Instance.Backups.Invalidate();
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }
}

public sealed class JunkViewModel : PageViewModel
{
    private bool _isBusy;
    private string _status = L.T("Scan to see how much space can be freed.");
    private CancellationTokenSource? _cts;

    public List<JunkCategory> Categories { get; } = JunkService.Categories();
    public IEnumerable<JunkCategory> SystemItems => Categories.Where(c => c.Group == "System");
    public IEnumerable<JunkCategory> BrowserItems => Categories.Where(c => c.Group == "Browsers");
    public IEnumerable<JunkCategory> PrivacyItems => Categories.Where(c => c.Group == "Privacy");

    public JunkViewModel()
    {
        foreach (var c in Categories)
        {
            if (c.Group == "Privacy") c.IsChecked = false;
            c.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(JunkCategory.IsChecked)) OnPropertyChanged(nameof(TotalText));
            };
        }
        ScanCommand = new AsyncCommand(ScanAsync, () => !IsBusy);
        CleanCommand = new AsyncCommand(CleanAsync, () => !IsBusy && Categories.Any(c => c.IsChecked && c.Scanned && (c.Size > 0 || c.Count > 0)));
        StopCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    }

    public ICommand ScanCommand { get; }
    public ICommand CleanCommand { get; }
    public ICommand StopCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    public string Status { get => _status; private set => Set(ref _status, value); }
    public string TotalText => Format.Size(Categories.Where(c => c.IsChecked && c.Scanned).Sum(c => c.Size));

    private async Task ScanAsync()
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            foreach (var c in Categories)
            {
                c.Busy = true;
                Status = L.F("Scanning {0}", c.Name);
                var (size, count) = await Task.Run(() => c.Scan(c, _cts.Token));
                c.Size = size;
                c.Count = count;
                c.Scanned = true;
                c.Busy = false;
            }
            Status = L.F("{0} can be freed from the selected categories.", TotalText);
        }
        catch (OperationCanceledException) { Status = L.T("Scan stopped."); }
        finally
        {
            foreach (var c in Categories) c.Busy = false;
            IsBusy = false;
            OnPropertyChanged(nameof(TotalText));
        }
    }

    private async Task CleanAsync()
    {
        var targets = Categories.Where(c => c.IsChecked && c.Scanned && (c.Size > 0 || c.Count > 0)).ToList();
        if (!Dialogs.Confirm("Clean the selected categories?",
                string.Join(", ", targets.Select(t => t.Name)) + "\n\n" + L.T("These files are deleted permanently. Files in use are skipped."),
                "Clean", DialogKind.Danger)) return;

        IsBusy = true;
        _cts = new CancellationTokenSource();
        long freed = 0;
        int failed = 0;
        try
        {
            foreach (var c in targets)
            {
                c.Busy = true;
                Status = L.F("Cleaning {0}", c.Name);
                var (f, x) = await Task.Run(() => c.Clean(c, _cts.Token));
                freed += f;
                failed += x;
                var (size, count) = await Task.Run(() => c.Scan(c, _cts.Token));
                c.Size = size;
                c.Count = count;
                c.Busy = false;
            }
            Status = L.F("Freed {0}.", Format.Size(freed)) + (failed > 0 ? " " + L.F("{0} in use were skipped.", Format.Count(failed, "file")) : "");
        }
        catch (OperationCanceledException) { Status = L.F("Stopped. Freed {0}.", Format.Size(freed)); }
        finally
        {
            foreach (var c in Categories) c.Busy = false;
            IsBusy = false;
            OnPropertyChanged(nameof(TotalText));
        }
    }
}

public sealed class ExtensionsViewModel : PageViewModel
{
    private ExtensionItem? _selected;
    private string _summary = "";
    private bool _isLoading;

    public ObservableCollection<ExtensionItem> Items { get; } = new();

    public ExtensionsViewModel()
    {
        RefreshCommand = new AsyncCommand(SafeLoadAsync);
        RemoveCommand = new AsyncCommand(RemoveAsync, () => Targets().Count > 0);
        OpenFolderCommand = new RelayCommand(() => Proc.OpenFolder(Selected?.Path), () => Selected != null);
    }

    public ICommand RefreshCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand OpenFolderCommand { get; }

    public ExtensionItem? Selected { get => _selected; set => Set(ref _selected, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }

    protected override async Task LoadAsync()
    {
        IsLoading = true;
        var list = await Task.Run(BrowserExtensions.Load);
        Items.Clear();
        foreach (var e in list) Items.Add(e);
        int browsers = list.Select(e => e.Browser).Distinct().Count();
        Summary = L.F("{0} in {1}", Format.Count(list.Count, "extension"), Format.Count(browsers, "browser"));
        IsLoading = false;
    }

    private List<ExtensionItem> Targets()
    {
        var list = Items.Where(e => e.IsChecked).ToList();
        if (list.Count == 0 && Selected != null) list.Add(Selected);
        return list;
    }

    private async Task RemoveAsync()
    {
        var targets = Targets();
        var running = targets.Select(t => (t.Browser, t.ProcessName)).Distinct()
            .Where(b => ProcessTree.IsRunning(b.ProcessName)).Select(b => b.Browser).ToList();
        if (running.Count > 0)
        {
            Dialogs.Info(L.F("Close {0} first", string.Join(L.T(" and "), running)),
                "The browser rewrites its settings while it runs, so the extension would come back. Close it, then try again.",
                DialogKind.Warning);
            return;
        }
        if (!Dialogs.Confirm(targets.Count == 1 ? L.F("Remove \"{0}\"?", targets[0].Name) : L.F("Remove {0}?", Format.Count(targets.Count, "extension")),
                "The extension files go to the Recycle Bin and copies of the browser settings are kept in Backups.", "Remove", DialogKind.Danger))
            return;

        var session = BackupService.Begin(L.T("Browser extensions"));
        var errors = new List<string>();
        foreach (var t in targets)
        {
            try { BrowserExtensions.Remove(t, session); }
            catch (Exception ex) { errors.Add($"{t.Name}: {ex.Message}"); }
        }
        BackupService.Save(session);
        MainViewModel.Instance.Backups.Invalidate();
        if (errors.Count > 0) Dialogs.Error(string.Join("\n", errors), "Some extensions could not be removed");
        await SafeLoadAsync();
    }
}

public sealed class ShredderViewModel : PageViewModel
{
    private int _passes = 3;
    private bool _isBusy;
    private double _progress;
    private string _status = "";
    private ShredItem? _selected;
    private CancellationTokenSource? _cts;

    public ObservableCollection<ShredItem> Items { get; } = new();

    public ShredderViewModel()
    {
        AddFilesCommand = new RelayCommand(AddFiles, () => !IsBusy);
        AddFolderCommand = new RelayCommand(AddFolder, () => !IsBusy);
        RemoveCommand = new RelayCommand(() => { Items.Remove(Selected!); OnPropertyChanged(nameof(HasSsdItems)); OnPropertyChanged(nameof(TotalText)); }, () => Selected != null && !IsBusy);
        ClearCommand = new RelayCommand(() => { Items.Clear(); OnPropertyChanged(nameof(HasSsdItems)); OnPropertyChanged(nameof(TotalText)); }, () => Items.Count > 0 && !IsBusy);
        ShredCommand = new AsyncCommand(ShredAsync, () => Items.Count > 0 && !IsBusy);
        StopCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    }

    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand ShredCommand { get; }
    public ICommand StopCommand { get; }

    public int Passes { get => _passes; set => Set(ref _passes, value); }
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public ShredItem? Selected { get => _selected; set => Set(ref _selected, value); }
    public bool HasSsdItems => Items.Any(i => i.IsOnSsd);
    public string TotalText => Items.Count == 0 ? "" : $"{Format.Count(Items.Count, "item")} · {Format.Size(Items.Sum(i => i.Size))}";

    private void AddFiles()
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = L.T("Choose files to shred") };
        if (dlg.ShowDialog() == true) AddPaths(dlg.FileNames);
    }

    private void AddFolder()
    {
        var dlg = new OpenFolderDialog { Multiselect = true, Title = L.T("Choose folders to shred") };
        if (dlg.ShowDialog() == true) AddPaths(dlg.FolderNames);
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (Items.Any(i => i.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;
            bool folder = Directory.Exists(p);
            if (folder && LeftoverScanner.IsProtectedDirectory(p))
            {
                Dialogs.Error(L.F("{0} is a system or user folder and cannot be shredded.", p), "Protected folder");
                continue;
            }
            if (!folder && !File.Exists(p)) continue;
            long size = folder ? ShellOps.DirectorySize(p) : new FileInfo(p).Length;
            bool ssd = ShellOps.IsOnSsd(p);
            Items.Add(new ShredItem { Path = p, IsFolder = folder, Size = size, IsOnSsd = ssd });
        }
        OnPropertyChanged(nameof(HasSsdItems));
        OnPropertyChanged(nameof(TotalText));
    }

    private async Task ShredAsync()
    {
        if (!Dialogs.Confirm(L.F("Shred {0}?", Format.Count(Items.Count, "item")),
                "The data is overwritten and cannot be recovered by any tool, including the Recycle Bin.", "Shred permanently", DialogKind.Danger))
            return;

        IsBusy = true;
        _cts = new CancellationTokenSource();
        long total = Math.Max(1, Items.Sum(i => i.Size) * Passes);
        long done = 0;
        int failed = 0;
        foreach (var item in Items.ToList())
        {
            item.Status = L.T("Shredding");
            Status = item.Path;
            try
            {
                int passes = Passes;
                await Task.Run(() => Shredder.Shred(item.Path, passes, n =>
                {
                    done += n;
                    Progress = Math.Min(100, done * 100.0 / total);
                }, _cts.Token));
                item.Status = L.T("Shredded");
                item.Done = true;
            }
            catch (OperationCanceledException) { item.Status = L.T("Stopped"); break; }
            catch (Exception ex) { item.Status = L.T("Failed: ") + ex.Message; failed++; }
        }
        foreach (var done1 in Items.Where(i => i.Done).ToList()) Items.Remove(done1);
        Progress = 0;
        Status = failed > 0 ? L.F("{0} could not be shredded.", Format.Count(failed, "item")) : L.T(_cts.IsCancellationRequested ? "Stopped." : "Done. The data is gone for good.");
        IsBusy = false;
        OnPropertyChanged(nameof(HasSsdItems));
        OnPropertyChanged(nameof(TotalText));
    }
}

public sealed class BackupsViewModel : PageViewModel
{
    private BackupSession? _selected;
    private bool _loadingPoints;
    private bool _stale = true;
    private string _leftTab = "backups";

    public ObservableCollection<BackupSession> Sessions { get; } = new();
    public ObservableCollection<HistoryEntry> History { get; } = new();
    public ObservableCollection<RestorePointInfo> RestorePoints { get; } = new();

    public BackupsViewModel()
    {
        RefreshCommand = new AsyncCommand(SafeLoadAsync);
        RestoreCommand = new AsyncCommand(RestoreAsync, () => Selected?.RestorableCount > 0);
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        ClearHistoryCommand = new RelayCommand(ClearHistory, () => History.Count > 0);
        OpenFolderCommand = new RelayCommand(() => Proc.OpenFolder(Selected?.Folder ?? AppPaths.Backups));
        CreatePointCommand = new AsyncCommand(CreatePointAsync);
        DeletePointCommand = new AsyncCommand(DeletePointAsync, () => SelectedPoint != null);
        OpenSystemRestoreCommand = new RelayCommand(() =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("rstrui.exe") { UseShellExecute = true }));
    }

    public ICommand RefreshCommand { get; }
    public ICommand RestoreCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ClearHistoryCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand CreatePointCommand { get; }
    public ICommand OpenSystemRestoreCommand { get; }
    public ICommand DeletePointCommand { get; }

    public string LeftTab { get => _leftTab; set => Set(ref _leftTab, value); }
    public BackupSession? Selected { get => _selected; set => Set(ref _selected, value); }

    private RestorePointInfo? _selectedPoint;
    public RestorePointInfo? SelectedPoint { get => _selectedPoint; set => Set(ref _selectedPoint, value); }

    private async Task DeletePointAsync()
    {
        if (SelectedPoint == null) return;
        if (!Dialogs.Confirm(L.F("Delete the restore point \"{0}\"?", SelectedPoint.Description),
                "Windows keeps copies of files deleted after a restore point, so their space only comes back once it is gone. You will no longer be able to return to this point.",
                "Delete", DialogKind.Danger)) return;
        var point = SelectedPoint;
        var err = await Task.Run(() => Services.RestorePoints.Delete(point));
        if (err != null) Dialogs.Error(err, "Could not delete the restore point");
        await SafeLoadAsync();
    }
    public bool LoadingPoints { get => _loadingPoints; private set => Set(ref _loadingPoints, value); }

    /// <summary>Marks the list as outdated; it reloads the next time the page is shown.</summary>
    public void Invalidate()
    {
        _stale = true;
        if (MainViewModel.Instance.CurrentPage == this) _ = SafeLoadAsync();
    }

    public void OnShown()
    {
        if (_stale) _ = SafeLoadAsync();
    }

    protected override async Task LoadAsync()
    {
        _stale = false;
        Sessions.Clear();
        foreach (var s in BackupService.List()) Sessions.Add(s);
        Selected = Sessions.FirstOrDefault();

        History.Clear();
        foreach (var h in HistoryService.Load()) History.Add(h);

        LoadingPoints = true;
        var points = await Task.Run(Services.RestorePoints.ListAsync);
        RestorePoints.Clear();
        foreach (var p in points) RestorePoints.Add(p);
        LoadingPoints = false;
    }

    private async Task RestoreAsync()
    {
        if (Selected == null) return;
        if (!Dialogs.Confirm(L.F("Restore \"{0}\"?", Selected.Label),
                "Registry items, backed-up files and scheduled tasks from this backup are written back. Files sent to the Recycle Bin can be restored from there.",
                "Restore")) return;
        var (ok, failed, needsRestart) = await BackupService.RestoreAsync(Selected);
        string msg = failed > 0 ? L.F("{0} restored, {1} failed.", Format.Count(ok, "item"), failed) : L.F("{0} restored.", Format.Count(ok, "item"));
        if (needsRestart) msg += "\n\n" + L.T("Restored Windows services require a restart to take effect.");
        Dialogs.Info(failed == 0 ? "Restore complete" : "Restore finished with problems", msg,
            failed == 0 ? DialogKind.Success : DialogKind.Warning);
        _ = MainViewModel.Instance.Programs.SafeLoadAsync();
    }

    private void Delete()
    {
        if (Selected == null) return;
        if (!Dialogs.Confirm("Delete this backup?", "You will no longer be able to restore these items.", "Delete", DialogKind.Danger)) return;
        BackupService.Delete(Selected);
        Sessions.Remove(Selected);
        Selected = Sessions.FirstOrDefault();
    }

    private void ClearHistory()
    {
        if (!Dialogs.Confirm("Clear uninstall history?", "Only the log of past removals is cleared. Backups are kept.", "Clear", DialogKind.Danger)) return;
        HistoryService.Clear();
        History.Clear();
    }

    private async Task CreatePointAsync()
    {
        LoadingPoints = true;
        var err = await Services.RestorePoints.CreateAsync("Purgo manual restore point");
        LoadingPoints = false;
        if (err != null) Dialogs.Error(err, "Could not create a restore point");
        else Dialogs.Info("Restore point created", "You can return to this point from System Restore.", DialogKind.Success);
        await SafeLoadAsync();
    }
}

public sealed class SettingsViewModel : PageViewModel
{
    private static AppSettings S => SettingsStore.Current;
    private string _newExclusion = "";
    private string? _selectedExclusion;

    public ObservableCollection<string> Exclusions { get; } = new();

    public SettingsViewModel()
    {
        foreach (var ex in S.Exclusions) Exclusions.Add(ex);
        OpenDataFolderCommand = new RelayCommand(() => Proc.OpenFolder(AppPaths.DataDir));
        AddExclusionCommand = new RelayCommand(() =>
        {
            if (string.IsNullOrWhiteSpace(NewExclusion)) return;
            AddExclusionItem(NewExclusion.Trim());
            NewExclusion = "";
        }, () => !string.IsNullOrWhiteSpace(NewExclusion));
        BrowseExclusionFolderCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFolderDialog { Title = L.T("Select a folder to exclude from leftover scans") };
            if (dlg.ShowDialog() == true) AddExclusionItem(dlg.FolderName);
        });
        RemoveExclusionCommand = new RelayCommand(p =>
        {
            string? target = p as string ?? SelectedExclusion;
            if (target == null) return;
            Exclusions.Remove(target);
            S.Exclusions.Remove(target);
            SettingsStore.Save();
        });
    }

    public ICommand OpenDataFolderCommand { get; }
    public ICommand AddExclusionCommand { get; }
    public ICommand BrowseExclusionFolderCommand { get; }
    public ICommand RemoveExclusionCommand { get; }

    public string NewExclusion { get => _newExclusion; set { if (Set(ref _newExclusion, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? SelectedExclusion { get => _selectedExclusion; set => Set(ref _selectedExclusion, value); }

    public void AddExclusionItem(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (Exclusions.Contains(value, StringComparer.OrdinalIgnoreCase)) return;
        Exclusions.Add(value);
        S.Exclusions.Add(value);
        SettingsStore.Save();
    }

    public string Theme
    {
        get => S.Theme;
        set { S.Theme = value; Save(); App.ApplyTheme(value); }
    }

    public string Language
    {
        get => S.Language;
        set
        {
            if (S.Language == value) return;
            string previous = S.Language;
            S.Language = value;
            Save();
            if (Dialogs.Confirm(value == "ar" ? "إعادة تشغيل Purgo؟" : "Restart Purgo?",
                    value == "ar" ? "هيتم إعادة تشغيل البرنامج علشان يتحول للعربي." : "Purgo restarts to switch the language to English.",
                    value == "ar" ? "إعادة التشغيل" : "Restart", DialogKind.Info))
            {
                App.Restart("settings");
                return;
            }
            S.Language = previous;
            Save();
        }
    }

    public ScanMode DefaultScanMode { get => S.DefaultScanMode; set { S.DefaultScanMode = value; Save(); } }
    public bool CreateRestorePoint { get => S.CreateRestorePoint; set { S.CreateRestorePoint = value; Save(); } }
    public bool RecycleFiles { get => S.RecycleFiles; set { S.RecycleFiles = value; Save(); } }
    public bool ConfirmDeletion { get => S.ConfirmDeletion; set { S.ConfirmDeletion = value; Save(); } }
    public bool AutoCloseRunningApps { get => S.AutoCloseRunningApps; set { S.AutoCloseRunningApps = value; Save(); } }
    public bool RemoveProvisionedStoreApps { get => S.RemoveProvisionedStoreApps; set { S.RemoveProvisionedStoreApps = value; Save(); } }

    public bool EnableUninstallMonitor
    {
        get => S.EnableUninstallMonitor;
        set
        {
            S.EnableUninstallMonitor = value;
            Save();
            MainViewModel.Instance.UpdateMonitorState(value);
        }
    }

    public bool ShowSystemComponents
    {
        get => S.ShowSystemComponents;
        set { S.ShowSystemComponents = value; Save(); _ = MainViewModel.Instance.Programs.SafeLoadAsync(); }
    }

    public bool ShowUpdates
    {
        get => S.ShowUpdates;
        set { S.ShowUpdates = value; Save(); _ = MainViewModel.Instance.Programs.SafeLoadAsync(); }
    }

    public string DataFolder => AppPaths.DataDir;
    public string Version => MainViewModel.Instance.Version;

    private void Save([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        SettingsStore.Save();
        OnPropertyChanged(name);
    }
}
