<div align="center">

<img src="Purgo/Assets/Purgo.png" alt="Purgo Logo" width="80" height="80" />

# Purgo

**A fast, safe, and thorough Windows uninstaller — with native English (LTR) & Arabic (RTL) UI.**

[![Version](https://img.shields.io/badge/version-v1.1.0-0078D4?style=flat-square)](https://github.com/abdullah45atef/Purgo/releases)
[![Build](https://github.com/abdullah45atef/Purgo/actions/workflows/build.yml/badge.svg)](https://github.com/abdullah45atef/Purgo/actions/workflows/build.yml)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-0078D4?style=flat-square)]()
[![.NET](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square)]()
[![License](https://img.shields.io/badge/license-MIT-22C55E?style=flat-square)](LICENSE)

[English](#-english) · [العربية](#-العربية) · [Download Latest Release](https://github.com/abdullah45atef/Purgo/releases/latest)

</div>

---

## 🇬🇧 English

**Purgo** completely removes programs from Windows: it closes locked background processes, runs the app's native uninstaller, waits for detached child processes, and then scans for every leftover file, folder, registry key, service, scheduled task, context menu handler, and `PATH` entry — letting you review everything before anything is deleted.

### ✨ Features

| Feature | Description |
|---|---|
| **Complete Uninstall** | Runs the native uninstaller (with accurate binary detection for MSI, Inno Setup, NSIS, Squirrel/Electron, WiX Burn, InstallShield, and Steam), tracks detached child processes, and scans leftovers afterwards. |
| **3 Scan Modes** | `Safe` (exact matches), `Moderate` (adds startup entries, services, scheduled tasks, context menus, `PATH`, native hosts, and shortcuts), and `Advanced` (adds COM, file associations, firewall rules, shell caches, and loose files). |
| **File-Lock & ACL Unlocker** | Uses Windows **Restart Manager** (`rstrtmgr.dll`) to detect and close locking processes/services, waits for services to fully stop, and falls back to **Take Ownership** for ACL-protected leftovers. |
| **Orphaned Leftovers Scanner** | System-wide scan for broken uninstall entries, dead shortcuts, missing App Paths, dead startup items, and missing `PATH` folders left by previously removed software. |
| **Real-Time Uninstall Monitor** | Lightweight watcher (`RegNotifyChangeKeyValue`, zero idle CPU) that detects apps uninstalled outside Purgo and offers to clean up their leftovers. |
| **Forced & Batch Uninstall** | Remove stubborn or broken programs by name, folder, or `.exe`; uninstall multiple programs in one batch with silent-flag support. |
| **Traced Installs** | Snapshot the system before and after installing (with optional auto-launch and noise filtering) for clean removal later. |
| **Hunter Mode** | Drag the crosshair onto any window to locate its owning program and uninstall it. |
| **Windows Apps (UWP / MSIX)** | Uninstall Store apps with optional `-AllUsers` and provisioned package removal to prevent Windows from reinstalling them. |
| **Startup Manager** | Enable, disable, or delete Registry `Run` entries, Startup folder shortcuts, and Logon/Boot **Scheduled Tasks**. |
| **Junk Cleaner** | Clean temp files, Windows Update cache (safely stops/restarts `wuauserv`), Delivery Optimization, WER/crash dumps, thumbnails, Recycle Bin, privacy history, and caches for Chrome, Edge, Brave, Vivaldi, Opera, Opera GX, Firefox, LibreWolf, Waterfox, Floorp, and Zen. |
| **Browser Extensions** | Inspect and remove extensions across Chromium and Gecko browsers without corrupting `Secure Preferences`. |
| **File Shredder** | Secure overwrite (1-pass random, 3-pass DoD 5220.22-M, 7-pass extended) with **SSD detection warning** and reparse-point safety. |
| **Backups & History** | Automatic `.reg` / XML / file backups before deletion, Windows System Restore point management, and full Uninstall History log. |
| **Exclusions & Export** | Whitelist protected programs/folders from scans; export installed program lists as CSV or HTML reports. |
| **Themes & Bilingual UI** | Dark / Light / System themes with complete English (LTR) and Arabic (RTL) localization. |

### 🛡️ Safety First

- **Review before delete** — only high-confidence leftovers are auto-checked; medium/low confidence items require manual review.
- **Protected system locations** — OS folders, user profile roots, critical Windows services, and core registry keys cannot be deleted.
- **Symlink / junction protection** — permanent deletion and the shredder never traverse NTFS reparse points.
- **Multi-version collision guard** — checks currently installed sibling programs before flagging shared folders/keys (e.g. Python 3.11 vs 3.12).
- **Backup before delete** — registry keys/values, tasks, `PATH` edits, and modified browser preference files are backed up first and can be restored from **Backups**. Deleted files go to the Recycle Bin by default.
- **Cancelled uninstaller detection** — per-program check in batch mode unchecks leftovers only for programs that still appear installed.

### 📥 Download & Run

1. Download `Purgo.exe` from [**Releases**](https://github.com/abdullah45atef/Purgo/releases/latest).
2. Run it — it is a self-contained single-file executable (no .NET runtime installation required) and requests Administrator privileges automatically.
3. Open a specific page directly via CLI:
   ```powershell
   Purgo.exe --page junk
   ```
   Supported pages: `programs`, `store`, `traces`, `forced`, `startup`, `junk`, `extensions`, `shredder`, `backups`, `settings`.

> Data, logs, traces, and backups are stored in `C:\ProgramData\Purgo`.

### 🛠️ Build from Source

Requires the **.NET 8 SDK** on Windows.

```powershell
# Clone
git clone https://github.com/abdullah45atef/Purgo.git
cd Purgo

# Dev build (no UAC prompt)
dotnet build Purgo -p:NoElevate=true

# Publish self-contained single-file executable (or run build.bat)
dotnet publish Purgo -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o Release
```

### 📁 Project Structure

```text
Purgo/
├── Purgo/
│   ├── Assets/           # App icon & logo
│   ├── Core/             # Localization (EN/AR), MVVM helpers, converters, formatting
│   ├── Models/           # Data models
│   ├── Native/           # Win32 P/Invoke (Restart Manager, Shell, Registry, SSD IOCTL, DWM)
│   ├── Services/         # Uninstaller runner, leftover/orphan scanners, remover, monitor, tools
│   ├── Themes/           # Dark/Light themes and WPF control styles
│   ├── ViewModels/       # MVVM view models
│   └── Views/            # WPF views and dialogs
├── .github/
│   ├── ISSUE_TEMPLATE/   # Bug report & feature request templates
│   └── workflows/        # Automated build & release CI (GitHub Actions)
├── build.bat             # One-click single-file Release build
├── CHANGELOG.md
├── CONTRIBUTING.md
└── LICENSE
```

---

## 🇸🇦 العربية

**Purgo** برنامج لإزالة البرامج من ويندوز بالكامل وبأمان: يغلق العمليات الخلفية الماسكة للملفات، ويشغّل أداة الإزالة الأصلية وينتظرها هي وأي عمليات فرعية أو منفصلة، وبعدها يفحص كل البقايا (ملفات، مجلدات، مفاتيح ريجستري، خدمات، مهام مجدولة، قوائم الكليك يمين، ومتغير `PATH`) ويعرضها عليك قبل ما يمسح أي حاجة.

### أبرز المميزات
- **إزالة كاملة** مع كشف حقيقي لأنواع المثبتات (`MSI`, `Inno Setup`, `NSIS`, `Squirrel/Electron`, `WiX Burn`, `InstallShield`, `Steam`).
- **3 مستويات فحص** (`Safe` / `Moderate` / `Advanced`) + **حماية ضد تداخل الإصدارات** (مثل Python 3.11 و 3.12).
- **فك القفل والصلاحيات** باستخدام **Windows Restart Manager** وأخذ الملكية (`Take Ownership`)، وانتظار توقف الخدمات فعليًا قبل الحذف.
- **فحص البقايا اليتيمة (Orphaned Leftovers)** للعثور على بقايا برامج حُذفت سابقًا.
- **مراقب الإزالة الخارجية** لإشعارك فور حذف أي برنامج من إعدادات ويندوز وتنظيف بقاياه.
- **إزالة إجبارية وجماعية** + **تتبّع التثبيتات (Traced Installs)** + **وضع الصياد (Hunter Mode)**.
- **إزالة تطبيقات المتجر (UWP / MSIX)** مع خيار الإزالة لكل المستخدمين لمنع إعادة تثبيتها.
- **مدير بدء التشغيل** (مفاتيح الريجستري، المجلدات، والمهام المجدولة عند الدخول/الإقلاع).
- **منظف الملفات الزائدة** (بما فيها كاش التحديثات مع إيقاف/تشغيل `wuauserv` بأمان، وChrome / Edge / Brave / Vivaldi / Opera / Opera GX / Firefox / LibreWolf / Waterfox / Floorp / Zen).
- **إدارة إضافات المتصفحات** بأمان بدون إتلاف `Secure Preferences`.
- **تمزيق الملفات** مع كشف أقراص **SSD** وتحذير تلقائي، ومنع تتبع الروابط (`Junctions / Symlinks`).
- **نسخ احتياطية `.reg` و`XML` + سجل الحذف + نقاط استعادة النظام + قائمة استثناءات**.
- **واجهة عربية (RTL) وإنجليزية (LTR)** بالكامل مع ثيم **Dark / Light / System**.

### التشغيل
- حمّل ملف `Purgo.exe` من صفحة [**Releases**](https://github.com/abdullah45atef/Purgo/releases/latest).
- ملف واحد جاهز ومستقل، مش محتاج تثبيت .NET، وبيطلب صلاحيات المسؤول تلقائيًا.
- البيانات والنسخ الاحتياطية والسجلات بتتحفظ في: `C:\ProgramData\Purgo`.

---

## 📄 License

Licensed under the [MIT License](LICENSE).
