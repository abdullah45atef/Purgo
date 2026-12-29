# Changelog

All notable changes to **Purgo** are documented in this file.

## [1.1.0] - 2026-11-20

### Fixed
- Fixed leftover scanner dropping a program's own name when it matched its publisher name (e.g. Discord, Zoom, Notion, AnyDesk, Bitwarden, Obsidian).
- Fixed uninstallers locking their own installation folder by running them with `%TEMP%` as the working directory.
- Fixed `ProcessTree.WaitAsync` exiting early for detached uninstallers (`msiexec`, Inno Setup `_iu*.tmp`, NSIS `Au_.exe`, and install-folder helpers).
- Fixed service deletion racing ahead while a service was still in `STOP_PENDING` state.
- Fixed batch uninstall unchecking all programs' leftovers when only one program failed to uninstall.
- Fixed symlink/junction traversal safety risk in both permanent deletion (`ShellOps`) and `File Shredder`.
- Fixed `ReadOnly` folder deletion failures by clearing attributes before removing directories.
- Fixed Chrome/Edge `Secure Preferences` corruption (`super_mac`) by editing `Preferences` only and cleaning external extension registry keys.
- Fixed Windows Update cache cleanup to safely stop/restart `wuauserv`, and respected `MinAgeHours` when pruning empty temp directories.
- Fixed `TraceService` skipping `Microsoft`, `Google`, and `Mozilla` paths while filtering noisy cache/log/temp files.
- Fixed `ForcedViewModel` event subscription leak on reload and `ProgramsViewModel` detail-loading race condition.
- Fixed `RunOnce` incorrectly constructing a `StartupApproved\RunOnce` path in `ScanRunKeys`.

### Added
- **Windows Restart Manager integration (`ProcessUnlocker`)** to detect and close running processes and services locking files before deletion.
- **Take Ownership (ACL) fallback** for locked files, folders, and registry keys.
- **Orphaned Leftovers Scanner (`OrphanScanner`)** to find broken uninstall entries, dead shortcuts, missing App Paths, dead Run entries, and missing `PATH` segments.
- **Real-time External Uninstall Monitor (`UninstallMonitor`)** using `RegNotifyChangeKeyValue` (zero idle CPU) to offer leftover cleanup when programs are uninstalled outside Purgo.
- **Exclusions / Whitelist** manager in Settings and right-click context menu on Programs.
- **Uninstall History** tab in Backups alongside restorable file backups (including browser extension preference backups).
- **Expanded leftover detection**: context menus & `ShellEx` handlers, environment `PATH`, `.url` shortcuts (Steam/Epic), browser `NativeMessagingHosts`, `Package Cache` GUID folders, duplicate uninstall keys (`AdditionalRegistryKeys`), UTF-16 task XML parsing, and `\??\` / `ServiceDll` service paths.
- **Multi-version sibling collision protection** so uninstalling e.g. Python 3.11 won't flag shared folders or keys belonging to Python 3.12.
- **Accurate installer detection** (binary sniffing for NSIS/Inno Setup/InstallShield, plus Squirrel/Electron, WiX Burn, Steam, and MSI silent flags).
- **Store apps `-AllUsers` & provisioned package removal** option to prevent automatic reinstall.
- **Auto-launch installer option** in Traced Installs.
- **Scheduled Tasks (Logon/Boot)** management in Startup.
- **SSD detection & warning** in File Shredder.
- **Expanded browser support**: Opera GX, Vivaldi, LibreWolf, Waterfox, Floorp, and Zen.
- Complete Arabic (RTL) localization for all new features.

## [1.0.0] - Initial Release
- Complete program uninstaller with 3 leftover scan levels (`Safe`, `Moderate`, `Advanced`).
- Forced uninstall, Quick/Batch uninstall, Install tracing, and Hunter mode.
- Windows Store apps (UWP / MSIX) manager.
- Startup manager, Junk cleaner, Browser extensions manager, and File shredder.
- Automatic `.reg` backups and Windows System Restore point management.
- CSV & HTML program list export.
- Dark / Light / System themes with full English (LTR) and Arabic (RTL) support.
