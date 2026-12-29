using Microsoft.Win32;
using Purgo.Models;
using Purgo.Native;

namespace Purgo.Services;

/// <summary>
/// Watches the Windows Uninstall registry keys using RegNotifyChangeKeyValue (zero CPU while idle).
/// When a program is uninstalled outside Purgo, raises ProgramRemoved with the pre-removal snapshot
/// so Purgo can offer to scan its leftovers immediately.
/// </summary>
public sealed class UninstallMonitor : IDisposable
{
    public event Action<InstalledProgram>? ProgramRemoved;

    private CancellationTokenSource? _cts;
    private Dictionary<string, InstalledProgram> _known = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _paused;

    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

    /// <summary>Pauses notifications while Purgo itself is running an uninstall wizard.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused) RefreshBaseline();
    }

    public void RefreshBaseline()
    {
        try
        {
            var list = ProgramInventory.Load(includeSystem: false, includeUpdates: false);
            _known = list.ToDictionary(p => p.RegistryKey, p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch { }
    }

    public void Start()
    {
        if (IsRunning) return;
        RefreshBaseline();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => WatchLoopAsync(ct), ct);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        var keys = new List<RegistryKey>();
        var events = new List<AutoResetEvent>();
        try
        {
            foreach (var root in ProgramInventory.UninstallRoots)
            {
                var k = Reg.Open(root);
                if (k == null) continue;
                var ev = new AutoResetEvent(false);
                int rc = NativeMethods.RegNotifyChangeKeyValue(k.Handle, false, NativeMethods.REG_NOTIFY_CHANGE_NAME, ev.SafeWaitHandle, true);
                if (rc == 0)
                {
                    keys.Add(k);
                    events.Add(ev);
                }
                else
                {
                    ev.Dispose();
                    k.Dispose();
                }
            }

            if (events.Count == 0) return;

            var handles = events.Cast<WaitHandle>().Append(ct.WaitHandle).ToArray();
            while (!ct.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (ct.IsCancellationRequested || idx == handles.Length - 1) break;

                // Re-arm the triggered registry key notification.
                if (idx >= 0 && idx < keys.Count)
                {
                    NativeMethods.RegNotifyChangeKeyValue(keys[idx].Handle, false,
                        NativeMethods.REG_NOTIFY_CHANGE_NAME, events[idx].SafeWaitHandle, true);
                }

                // Wait briefly for the external uninstaller to finish writing/removing keys.
                try { await Task.Delay(2500, ct); } catch (OperationCanceledException) { break; }
                if (_paused) { RefreshBaseline(); continue; }

                var currentList = ProgramInventory.Load(includeSystem: false, includeUpdates: false);
                var currentMap = currentList.ToDictionary(p => p.RegistryKey, p => p, StringComparer.OrdinalIgnoreCase);

                var removed = _known.Values
                    .Where(old => !currentMap.ContainsKey(old.RegistryKey) && !Reg.KeyExists(old.RegistryKey))
                    .ToList();

                _known = currentMap;

                foreach (var prog in removed)
                {
                    if (!SettingsStore.IsExcluded(prog.Name))
                        ProgramRemoved?.Invoke(prog);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppPaths.Log("UninstallMonitor error: " + ex.Message); }
        finally
        {
            foreach (var ev in events) ev.Dispose();
            foreach (var k in keys) k.Dispose();
        }
    }

    public void Dispose() => Stop();
}
