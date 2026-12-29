using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Purgo.Core;
using Purgo.Models;
using Purgo.Services;
using Purgo.Views;

namespace Purgo.ViewModels;

/// <summary>Everything the uninstall wizard needs to know about one run.</summary>
public sealed class UninstallJob
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public ImageSource? Icon { get; init; }
    public List<InstalledProgram> Programs { get; } = new();
    public List<StoreApp> StoreApps { get; } = new();
    public List<ScanTarget> Targets { get; } = new();
    public TraceRecord? Trace { get; init; }
    public bool Quiet { get; init; }
    public bool Forced { get; init; }
    public bool OrphanScan { get; init; }
    public ScanMode? PreferredMode { get; init; }

    public string Initial => Title.FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant();
    public bool HasUninstaller => Programs.Count > 0 || StoreApps.Count > 0;

    public static UninstallJob ForPrograms(IReadOnlyList<InstalledProgram> programs, bool quiet)
    {
        var first = programs[0];
        var job = new UninstallJob
        {
            Title = programs.Count == 1 ? first.Name : Format.Count(programs.Count, "program"),
            Subtitle = programs.Count == 1
                ? string.Join("  ·  ", new[] { first.Publisher, first.Version }.Where(s => !string.IsNullOrWhiteSpace(s)))
                : string.Join(", ", programs.Take(4).Select(p => p.Name)) + (programs.Count > 4 ? "…" : ""),
            Icon = programs.Count == 1 ? first.Icon : null,
            Quiet = quiet,
        };
        job.Programs.AddRange(programs);
        job.Targets.AddRange(programs.Select(ScanTarget.FromProgram));
        return job;
    }

    public static UninstallJob ForForced(ScanTarget target, string title, ImageSource? icon, ScanMode mode = ScanMode.Advanced)
    {
        var job = new UninstallJob
        {
            Title = title, Subtitle = L.T("Forced uninstall  ·  leftovers only"), Icon = icon, Forced = true, PreferredMode = mode,
        };
        job.Targets.Add(target);
        return job;
    }

    public static UninstallJob ForOrphans() => new()
    {
        Title = L.T("Orphaned leftovers"),
        Subtitle = L.T("System-wide scan for leftovers from previously removed programs"),
        Forced = true,
        OrphanScan = true,
        PreferredMode = ScanMode.Advanced,
    };

    public static UninstallJob ForStoreApps(IReadOnlyList<StoreApp> apps)
    {
        var job = new UninstallJob
        {
            Title = apps.Count == 1 ? apps[0].DisplayName : Format.Count(apps.Count, "app"),
            Subtitle = apps.Count == 1 ? $"{apps[0].Publisher}  ·  {apps[0].Version}" : string.Join(", ", apps.Take(4).Select(a => a.DisplayName)),
            Icon = apps.Count == 1 ? apps[0].Icon : null,
        };
        job.StoreApps.AddRange(apps);
        job.Targets.AddRange(apps.Select(ScanTarget.FromStoreApp));
        return job;
    }

    public static UninstallJob ForTrace(TraceRecord trace)
    {
        var job = new UninstallJob { Title = trace.Name, Subtitle = L.F("Traced install  ·  {0}", trace.CreatedText), Trace = trace };
        if (trace.UninstallKey != null && ProgramInventory.ReadEntry(trace.UninstallKey) is { } program)
        {
            job.Programs.Add(program);
            job.Targets.Add(ScanTarget.FromProgram(program));
        }
        else
        {
            // Even if the uninstall key is already gone, still build a ScanTarget from traced folders so LeftoverScanner helps clean up.
            var target = new ScanTarget { Name = trace.ProgramName ?? trace.Name, UninstallKey = trace.UninstallKey };
            foreach (var dir in trace.Items.Where(i => i.Kind == LeftoverKind.Folder).Select(i => i.Path).Take(5))
                target.AddPath(dir);
            job.Targets.Add(target);
        }
        return job;
    }
}

public enum WizardStep { Prepare, Uninstalling, Scanning, Review, Removing, Done }

public sealed class StepItem : ObservableObject
{
    private readonly string _label = "";
    public required string Label { get => L.T(_label); init => _label = value; }
    public required int Index { get; init; }
    public string Number => (Index + 1).ToString();

    private bool _isActive, _isDone;
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }
    public bool IsDone { get => _isDone; set => Set(ref _isDone, value); }
}

public sealed class UninstallViewModel : ObservableObject
{
    private WizardStep _step = WizardStep.Prepare;
    private ScanMode _mode = SettingsStore.Current.DefaultScanMode;
    private bool _createRestorePoint = SettingsStore.Current.CreateRestorePoint;
    private bool _quiet;
    private string _status = "";
    private string _tab = "registry";
    private string? _warning;
    private string _resultTitle = "";
    private string _resultText = "";
    private bool _resultOk = true;
    private string? _backupId;
    private CancellationTokenSource _skipWait = new();
    private CancellationTokenSource? _scanCts;
    private bool _waitingForUninstaller;

    public UninstallJob Job { get; }
    public ObservableCollection<string> Log { get; } = new();
    public ObservableCollection<LeftoverItem> RegistryItems { get; } = new();
    public ObservableCollection<LeftoverItem> FileItems { get; } = new();
    public ObservableCollection<LeftoverItem> OtherItems { get; } = new();
    public List<StepItem> Steps { get; }

    private readonly ListCollectionView _registryView, _fileView, _otherView;

    public event Action? CloseRequested;

    /// <summary>True once anything on the system was changed, so the program list should be refreshed.</summary>
    public bool ChangedSystem { get; private set; }

    public UninstallViewModel(UninstallJob job)
    {
        Job = job;
        _quiet = job.Quiet;
        if (job.PreferredMode is { } mode) _mode = mode;

        Steps = (job.HasUninstaller
                ? new[] { "Prepare", "Uninstall", "Scan", "Review", "Done" }
                : new[] { "Prepare", "Scan", "Review", "Done" })
            .Select((label, i) => new StepItem { Label = label, Index = i }).ToList();

        _registryView = Grouped(RegistryItems);
        _fileView = Grouped(FileItems);
        _otherView = Grouped(OtherItems);

        StartCommand = new AsyncCommand(StartAsync, () => Step == WizardStep.Prepare);
        SkipWaitCommand = new RelayCommand(() => _skipWait.Cancel(), () => _waitingForUninstaller);
        CancelScanCommand = new RelayCommand(() => _scanCts?.Cancel(), () => Step == WizardStep.Scanning);
        DeleteCommand = new AsyncCommand(DeleteAsync, () => Step == WizardStep.Review && SelectedCount > 0);
        SelectAllCommand = new RelayCommand(() => SetChecks(_ => true));
        SelectNoneCommand = new RelayCommand(() => SetChecks(_ => false));
        SelectRecommendedCommand = new RelayCommand(() => SetChecks(i => i.Confidence == Confidence.High));
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(), () => Step is WizardStep.Prepare or WizardStep.Review or WizardStep.Done);
        OpenBackupsCommand = new RelayCommand(() =>
        {
            CloseRequested?.Invoke();
            MainViewModel.Instance.Navigate("backups");
        });
        OpenItemCommand = new RelayCommand(p =>
        {
            if (p is not LeftoverItem item) return;
            if (item.IsRegistry) Reg.OpenInRegedit(item.Path);
            else Proc.OpenFolder(item.Path);
        });
        UpdateSteps();
    }

    private static ListCollectionView Grouped(ObservableCollection<LeftoverItem> source)
    {
        var view = new ListCollectionView(source);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LeftoverItem.CategoryText)));
        return view;
    }

    public ICommand StartCommand { get; }
    public ICommand SkipWaitCommand { get; }
    public ICommand CancelScanCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand SelectRecommendedCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand OpenBackupsCommand { get; }
    public ICommand OpenItemCommand { get; }

    public WizardStep Step
    {
        get => _step;
        private set
        {
            if (!Set(ref _step, value)) return;
            UpdateSteps();
            OnPropertyChanged(nameof(IsBusy));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsBusy => Step is WizardStep.Uninstalling or WizardStep.Scanning or WizardStep.Removing;

    public ScanMode Mode { get => _mode; set { if (Set(ref _mode, value)) OnPropertyChanged(nameof(ModeLabel)); } }
    public string ModeLabel => L.F("{0} scan", L.T(Mode.ToString()));
    public bool CreateRestorePoint { get => _createRestorePoint; set => Set(ref _createRestorePoint, value); }
    public bool Quiet { get => _quiet; set => Set(ref _quiet, value); }
    public bool CanQuiet => Job.Programs.Any(p => p.CanRunQuiet);
    public bool ShowScanModes => !Job.OrphanScan;

    public string? Notice => Job.Programs.Any(UninstallRunner.IsEdge)
        ? L.T("Microsoft blocks removing Edge in many regions, so Purgo closes Edge and runs its uninstaller in forced mode. Windows Update may install Edge again later. The WebView2 Runtime is left alone because other apps need it.")
        : null;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string? Warning { get => _warning; private set => Set(ref _warning, value); }
    public string ResultTitle { get => _resultTitle; private set => Set(ref _resultTitle, value); }
    public string ResultText { get => _resultText; private set => Set(ref _resultText, value); }
    public bool ResultOk { get => _resultOk; private set => Set(ref _resultOk, value); }
    public string? BackupId { get => _backupId; private set => Set(ref _backupId, value); }
    public bool WaitingForUninstaller
    {
        get => _waitingForUninstaller;
        private set { if (Set(ref _waitingForUninstaller, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    public string StartLabel => L.T(Job.OrphanScan ? "Start scan" : Job.Forced ? "Scan for leftovers" : Job.HasUninstaller ? "Uninstall" : "Scan");

    public string Tab
    {
        get => _tab;
        set { if (Set(ref _tab, value)) OnPropertyChanged(nameof(ActiveView)); }
    }

    public ICollectionView ActiveView => Tab switch { "files" => _fileView, "other" => _otherView, _ => _registryView };

    private IEnumerable<LeftoverItem> AllItems => RegistryItems.Concat(FileItems).Concat(OtherItems);
    public int SelectedCount => AllItems.Count(i => i.IsChecked);
    public int TotalCount => RegistryItems.Count + FileItems.Count + OtherItems.Count;
    public string SelectionText => L.F("{0} of {1} selected", SelectedCount, TotalCount) +
                                   (AllItems.Where(i => i.IsChecked).Sum(i => i.Size) is > 0 and var s ? $"  ·  {Format.Size(s)}" : "");
    public string FoundText
    {
        get
        {
            long size = FileItems.Sum(i => i.Size);
            var parts = new List<string> { Format.Count(RegistryItems.Count, "registry item") };
            parts.Add(Format.Count(FileItems.Count, "file or folder", "files and folders") + (size > 0 ? $" ({Format.Size(size)})" : ""));
            if (OtherItems.Count > 0) parts.Add(Format.Count(OtherItems.Count, "other item"));
            return string.Join("  ·  ", parts);
        }
    }

    private void UpdateSteps()
    {
        int active = Step switch
        {
            WizardStep.Prepare => 0,
            WizardStep.Uninstalling => 1,
            WizardStep.Scanning => Job.HasUninstaller ? 2 : 1,
            WizardStep.Review or WizardStep.Removing => Job.HasUninstaller ? 3 : 2,
            _ => Steps.Count - 1,
        };
        foreach (var s in Steps)
        {
            s.IsActive = s.Index == active;
            s.IsDone = s.Index < active || Step == WizardStep.Done;
        }
    }

    private void AddLog(string line)
    {
        void Add() => Log.Add($"{DateTime.Now:HH:mm:ss}   {line}");
        if (Application.Current.Dispatcher.CheckAccess()) Add();
        else Application.Current.Dispatcher.Invoke(Add);
    }

    private void SetStatus(string text)
    {
        if (Application.Current.Dispatcher.CheckAccess()) Status = text;
        else Application.Current.Dispatcher.BeginInvoke(() => Status = text);
    }

    private async Task EnsureProcessesClosedAsync(List<LockingProcess> procs, string reasonTitle)
    {
        if (procs.Count == 0) return;
        var names = string.Join(", ", procs.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
        bool shouldClose = SettingsStore.Current.AutoCloseRunningApps;
        if (!shouldClose)
        {
            shouldClose = Dialogs.Confirm(
                reasonTitle,
                L.F("The following running processes belong to or lock files of this program:\n{0}\n\nClose them so removal can complete cleanly?", names),
                L.T("Close processes"));
        }
        if (shouldClose)
        {
            AddLog(L.F("Closing running processes: {0}", names));
            await ProcessUnlocker.CloseProcessesAsync(procs, AddLog);
        }
    }

    private async Task StartAsync()
    {
        Step = Job.HasUninstaller ? WizardStep.Uninstalling : WizardStep.Scanning;
        MainViewModel.Instance.Monitor.SetPaused(true);

        try
        {
            if (CreateRestorePoint)
            {
                Status = L.T("Creating a system restore point");
                AddLog(L.T("Creating a system restore point…"));
                var err = await RestorePoints.CreateAsync("Purgo: before removing " + Job.Title);
                AddLog(err == null ? L.T("Restore point created.") : L.T("Restore point was not created: ") + err);
            }

            var stillInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int idx = 0; idx < Job.Programs.Count; idx++)
            {
                var program = Job.Programs[idx];
                var target = idx < Job.Targets.Count ? Job.Targets[idx] : ScanTarget.FromProgram(program);

                // Close running processes belonging to the app before launching its uninstaller.
                var running = await Task.Run(() => ProcessUnlocker.FindRunningForTarget(target));
                if (running.Count > 0)
                    await EnsureProcessesClosedAsync(running, L.F("{0} is currently running", program.Name));

                Status = L.F("Waiting for the uninstaller of {0}", program.Name);
                AddLog(L.F("Starting the uninstaller of {0}", program.Name));
                _skipWait = new CancellationTokenSource();
                WaitingForUninstaller = true;
                UninstallOutcome outcome;
                try { outcome = await UninstallRunner.RunAsync(program, Quiet && program.CanRunQuiet, AddLog, _skipWait.Token); }
                catch (Exception ex) { outcome = new UninstallOutcome(false, false, null, ex.Message); }
                WaitingForUninstaller = false;
                ChangedSystem = true;

                if (outcome.UninstallerMissing) AddLog(L.T("The uninstaller is missing. Purgo will remove the program's leftovers instead."));
                else if (outcome.Error != null) AddLog(L.T("Could not run the uninstaller: ") + outcome.Error);
                else if (_skipWait.IsCancellationRequested) AddLog(L.T("Stopped waiting for the uninstaller."));
                else AddLog(outcome.ExitCode is { } code ? L.F("Uninstaller finished (exit code {0}).", code) : L.T("Uninstaller finished."));

                if (outcome.Launched && !_skipWait.IsCancellationRequested && Reg.KeyExists(program.RegistryKey))
                {
                    await Task.Delay(1500);
                    if (Reg.KeyExists(program.RegistryKey)) stillInstalled.Add(program.Name);
                }
            }

            bool removeProvisioned = SettingsStore.Current.RemoveProvisionedStoreApps;
            foreach (var app in Job.StoreApps)
            {
                Status = L.F("Removing {0}", app.DisplayName);
                AddLog(L.F("Removing app package {0}", app.FullName));
                var err = await StoreAppService.RemoveAsync(app, removeProvisioned);
                AddLog(err == null ? L.T("Package removed.") : L.T("Package removal failed: ") + err);
                if (err != null) stillInstalled.Add(app.DisplayName);
                ChangedSystem = true;
            }

            await ScanAsync(stillInstalled);
        }
        finally
        {
            if (Step == WizardStep.Done) MainViewModel.Instance.Monitor.SetPaused(false);
        }
    }

    private async Task ScanAsync(HashSet<string> stillInstalled)
    {
        Step = WizardStep.Scanning;
        AddLog(Job.OrphanScan
            ? L.T("Scanning system for orphaned leftovers…")
            : L.F("Scanning for leftovers ({0} mode)…", L.T(Mode.ToString())));
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;
        var mode = Mode;

        List<LeftoverItem> found;
        try
        {
            found = await Task.Run(() =>
            {
                if (Job.OrphanScan)
                    return OrphanScanner.Scan(SetStatus, ct);

                // Load currently installed programs to guard against multi-version / sibling collisions.
                var otherInstalled = ProgramInventory.Load(includeSystem: true, includeUpdates: false);

                var all = new Dictionary<string, LeftoverItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in Job.Targets)
                {
                    foreach (var item in new LeftoverScanner(target, mode, SetStatus, ct, otherInstalled).Run())
                        all.TryAdd(item.Identity, item);
                }

                if (Job.Trace != null)
                {
                    SetStatus(L.T("Checking traced changes"));
                    foreach (var t in Job.Trace.Items.Where(TraceService.Exists))
                    {
                        if (SettingsStore.IsExcluded(t.Path)) continue;
                        if (t.Kind is LeftoverKind.File or LeftoverKind.Folder && LeftoverScanner.IsProtectedDirectory(t.Path)) continue;
                        if (t.Kind == LeftoverKind.RegistryKey && LeftoverScanner.IsProtectedKey(t.Path)) continue;

                        var item = new LeftoverItem
                        {
                            Kind = t.Kind, Path = t.Path, ValueName = t.ValueName, Category = "Recorded during install",
                            Reason = "Created by the setup while it was being traced", Confidence = Confidence.High,
                            OwnerProgram = Job.Trace.ProgramName ?? Job.Trace.Name, IsChecked = true,
                        };
                        if (item.Kind == LeftoverKind.Folder) item.Size = ShellOps.DirectorySize(item.Path);
                        else if (item.Kind == LeftoverKind.File) try { item.Size = new FileInfo(item.Path).Length; } catch { }
                        all[item.Identity] = item;
                    }
                }
                return all.Values.ToList();
            }, ct);
        }
        catch (OperationCanceledException)
        {
            AddLog(L.T("Scan cancelled."));
            found = new();
        }

        foreach (var i in found) i.PropertyChanged += OnItemChanged;
        foreach (var i in found.Where(i => i.IsRegistry)) RegistryItems.Add(i);
        foreach (var i in found.Where(i => i.IsFileSystem)) FileItems.Add(i);
        foreach (var i in found.Where(i => !i.IsRegistry && !i.IsFileSystem)) OtherItems.Add(i);

        // Batch-safe warning: ONLY uncheck items belonging to program(s) that are still installed!
        if (stillInstalled.Count > 0)
        {
            Warning = L.F("{0} still appears to be installed. The uninstaller may have been cancelled, so its items were unselected. Only remove them if you are sure.",
                string.Join(", ", stillInstalled));
            foreach (var i in found)
            {
                if (i.OwnerProgram == null || stillInstalled.Contains(i.OwnerProgram))
                    i.IsChecked = false;
            }
        }

        AddLog(L.F("Found {0} leftover item(s).", found.Count));
        RefreshCounts();

        if (found.Count == 0)
        {
            ResultOk = true;
            ResultTitle = Job.HasUninstaller ? L.F("{0} was removed cleanly", Job.Title) : L.T("Nothing left behind");
            ResultText = L.T(ct.IsCancellationRequested ? "The scan was cancelled before it finished." : "No leftover files or registry entries were found.");
            if (Job.HasUninstaller)
            {
                HistoryService.Record(new HistoryEntry
                {
                    ProgramName = Job.Title,
                    Mode = Mode.ToString(),
                    ItemsRemoved = 0,
                });
            }
            MainViewModel.Instance.Monitor.SetPaused(false);
            Step = WizardStep.Done;
            return;
        }

        Tab = RegistryItems.Count > 0 ? "registry" : FileItems.Count > 0 ? "files" : "other";
        OnPropertyChanged(nameof(ActiveView));
        Step = WizardStep.Review;
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftoverItem.IsChecked)) RefreshCounts();
    }

    private void RefreshCounts()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(FoundText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetChecks(Func<LeftoverItem, bool> rule)
    {
        foreach (var i in AllItems) i.IsChecked = rule(i);
    }

    private async Task DeleteAsync()
    {
        var selected = AllItems.Where(i => i.IsChecked).ToList();
        if (selected.Count == 0) return;
        bool recycle = SettingsStore.Current.RecycleFiles;
        if (SettingsStore.Current.ConfirmDeletion && !Dialogs.Confirm(
                L.F("Delete {0}?", Format.Count(selected.Count, "item")),
                L.T("Registry items are backed up first and can be restored from Backups.") + " " +
                L.T(recycle ? "Files and folders go to the Recycle Bin." : "Files and folders are deleted permanently."),
                L.T("Delete"), DialogKind.Danger))
            return;

        Step = WizardStep.Removing;
        ChangedSystem = true;
        MainViewModel.Instance.Monitor.SetPaused(true);

        try
        {
            // Use Restart Manager + target detection to close any processes locking selected files/folders.
            var filePaths = selected.Where(i => i.IsFileSystem).Select(i => i.Path).ToList();
            if (filePaths.Count > 0)
            {
                SetStatus(L.T("Checking for locked files…"));
                var locking = await Task.Run(() =>
                {
                    var list = ProcessUnlocker.FindLockingProcesses(filePaths);
                    foreach (var target in Job.Targets)
                        foreach (var p in ProcessUnlocker.FindRunningForTarget(target))
                            if (!list.Any(x => x.Pid == p.Pid)) list.Add(p);
                    return list;
                });
                if (locking.Count > 0)
                    await EnsureProcessesClosedAsync(locking, L.T("Files are in use"));
            }

            var report = await Task.Run(() => LeftoverRemover.RemoveAsync(selected, L.F("Leftovers of {0}", Job.Title), recycle, SetStatus));

            HistoryService.Record(new HistoryEntry
            {
                ProgramName = Job.Title,
                Mode = Job.OrphanScan ? "Orphans" : Job.Forced ? "Forced" : Mode.ToString(),
                ItemsRemoved = report.Deleted,
                ItemsFailed = report.Failed,
                ScheduledOnReboot = report.ScheduledOnReboot,
                FreedBytes = report.FreedBytes,
                BackupId = report.BackupId,
            });

            BackupId = report.BackupId;
            ResultOk = report.Failed == 0;
            ResultTitle = report.Failed == 0 ? L.F("{0} has been removed", Job.Title) : L.T("Removal finished with some problems");
            var lines = new List<string> { report.FreedBytes > 0 ? L.F("{0} removed, {1} freed.", Format.Count(report.Deleted, "item"), Format.Size(report.FreedBytes)) : L.F("{0} removed.", Format.Count(report.Deleted, "item")) };
            if (report.ScheduledOnReboot > 0) lines.Add(L.F("{0} in use will be removed when you restart Windows.", Format.Count(report.ScheduledOnReboot, "item")));
            if (report.Failed > 0) lines.Add(L.F("{0} could not be removed:", Format.Count(report.Failed, "item")) + "\n" + string.Join("\n", report.Errors.Take(6)));
            ResultText = string.Join("\n", lines);
            Step = WizardStep.Done;
        }
        finally
        {
            MainViewModel.Instance.Monitor.SetPaused(false);
        }
    }
}
