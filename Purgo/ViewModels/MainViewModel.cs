using System.Windows;
using System.Windows.Input;
using Purgo.Core;
using Purgo.Models;
using Purgo.Services;

namespace Purgo.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    private bool _activated;

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        _ = SafeLoadAsync();
    }

    public async Task SafeLoadAsync()
    {
        try { await LoadAsync(); }
        catch (Exception ex)
        {
            AppPaths.Log($"{GetType().Name} load failed: {ex}");
            Views.Dialogs.Error(ex.Message);
        }
    }

    protected virtual Task LoadAsync() => Task.CompletedTask;
}

public sealed class MainViewModel : ObservableObject
{
    public static MainViewModel Instance { get; } = new();

    private readonly Dictionary<string, PageViewModel> _pages;
    private string _currentKey = "";
    private PageViewModel? _currentPage;
    private InstalledProgram? _externalRemoved;

    public ProgramsViewModel Programs { get; } = new();
    public StoreAppsViewModel StoreApps { get; } = new();
    public TracesViewModel Traces { get; } = new();
    public ForcedViewModel Forced { get; } = new();
    public StartupViewModel Startup { get; } = new();
    public JunkViewModel Junk { get; } = new();
    public ExtensionsViewModel Extensions { get; } = new();
    public ShredderViewModel Shredder { get; } = new();
    public BackupsViewModel Backups { get; } = new();
    public SettingsViewModel Settings { get; } = new();

    public UninstallMonitor Monitor { get; } = new();

    public string Version { get; } = "v" + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.1.0");
    public bool IsElevated => AppPaths.IsElevated;

    private MainViewModel()
    {
        _pages = new()
        {
            ["programs"] = Programs, ["store"] = StoreApps, ["traces"] = Traces, ["forced"] = Forced,
            ["startup"] = Startup, ["junk"] = Junk, ["extensions"] = Extensions, ["shredder"] = Shredder,
            ["backups"] = Backups, ["settings"] = Settings,
        };
        NavigateCommand = new RelayCommand(p => Navigate(p as string ?? "programs"));
        ScanExternalRemovedCommand = new AsyncCommand(ScanExternalRemovedAsync, () => ExternalRemoved != null);
        DismissExternalRemovedCommand = new RelayCommand(() => ExternalRemoved = null);

        Monitor.ProgramRemoved += OnExternalProgramRemoved;
        if (SettingsStore.Current.EnableUninstallMonitor) Monitor.Start();

        Navigate("programs");
    }

    public ICommand NavigateCommand { get; }
    public ICommand ScanExternalRemovedCommand { get; }
    public ICommand DismissExternalRemovedCommand { get; }

    public string CurrentKey { get => _currentKey; private set => Set(ref _currentKey, value); }
    public PageViewModel? CurrentPage { get => _currentPage; private set => Set(ref _currentPage, value); }

    public InstalledProgram? ExternalRemoved
    {
        get => _externalRemoved;
        private set
        {
            if (!Set(ref _externalRemoved, value)) return;
            OnPropertyChanged(nameof(ExternalRemovedText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string ExternalRemovedText => ExternalRemoved == null
        ? ""
        : L.F("{0} was just uninstalled outside Purgo. Scan for leftovers?", ExternalRemoved.Name);

    public void UpdateMonitorState(bool enabled)
    {
        if (enabled) Monitor.Start();
        else Monitor.Stop();
    }

    private void OnExternalProgramRemoved(InstalledProgram prog)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ExternalRemoved = prog;
            _ = Programs.SafeLoadAsync();
        });
    }

    private async Task ScanExternalRemovedAsync()
    {
        var prog = ExternalRemoved;
        if (prog == null) return;
        ExternalRemoved = null;
        await Programs.RunJob(UninstallJob.ForForced(ScanTarget.FromProgram(prog), prog.Name, prog.Icon));
    }

    public void Navigate(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        CurrentKey = key;
        CurrentPage = page;
        page.Activate();
        if (page == Backups) Backups.OnShown();
    }
}
