# PC Optimizer

A WPF desktop app for Windows 10/11 (x64) that scans the PC, shows what it found and applies only the fixes you select. It covers three areas: cache cleanup, startup and power performance, and safe registry cleanup.

Every change follows the same order: **scan (read-only) → preview → you confirm → back up → apply → report**. Nothing is pre-selected.

## Build and run

Requirements: Windows 10/11 x64. You need the .NET 10 SDK to build and the .NET 10 Desktop Runtime to run.

```powershell
dotnet build PCOptimizer.sln -c Release
dotnet test  PCOptimizer.sln -c Release
# Run (Windows shows a UAC prompt; the app requires administrator rights):
.\src\PCOptimizer.App\bin\Release\net10.0-windows\win-x64\PCOptimizer.exe
```

Single-file publish (optional):

```powershell
dotnet publish src\PCOptimizer.App -c Release -p:PublishSingleFile=true -o publish
```

### Why administrator?
`app.manifest` declares `requireAdministrator`. Cleaning `C:\Windows\Temp` and the Windows Update cache, editing HKLM keys and creating restore points all need admin rights.

If you sign in as a standard user and elevate with a **different** admin account, `%TEMP%`, `%LOCALAPPDATA%` and HKCU belong to that admin account. Per-user caches, HKCU startup entries and the app's own data folder are then the admin's, not yours.

## Solution layout

| Project | Contents |
|---|---|
| `src/PCOptimizer.Core` | Scanners and cleaners (`IScanner` / `ICleaner`), safety layer (`PathAllowlist`, `SafeFileDeleter`, `RegistryChangeGuard`), Windows implementations behind `IFileSystem` / `IRegistry` / `ICommandRunner` etc. |
| `src/PCOptimizer.App` | WPF views and MVVM view models (CommunityToolkit.Mvvm). Code-behind only calls `InitializeComponent`; `App.xaml.cs` is the composition root. |
| `tests/PCOptimizer.Tests` | xUnit tests. Cleaners run against per-test temp directories, and registry code runs against an in-memory fake. Tests never clean the real machine. |

## What each cleaner touches

All file deletion goes through `SafeFileDeleter`. It re-checks every path against `PathAllowlist` immediately before deleting. A path must meet all of these:

- It is **strictly inside** one of the roots below. It can never be the root itself.
- It is **not** inside `C:\Windows\System32`, `SysWOW64`, `WinSxS`, `Program Files`, `Program Files (x86)`, or the user's Documents, Desktop or Downloads folders. This applies even if a root would otherwise cover it.
- **No junction or symlink** sits anywhere between the root and the file. Scanning also never follows reparse points.
- It is a local, fully-qualified path. UNC paths, device paths, relative paths and alternate data streams are rejected.

Locked or in-use files are skipped without a retry. Processes are never killed.

| Category | Location(s) | Rule |
|---|---|---|
| User temp | `%TEMP%` | files older than 24 h |
| Windows temp | `C:\Windows\Temp` | files older than 24 h |
| Thumbnail cache | `%LOCALAPPDATA%\Microsoft\Windows\Explorer\thumbcache_*.db` | Explorer usually holds these open, so they are often skipped |
| Chrome / Edge cache | `…\User Data\<every profile>\Cache`, `Code Cache`, `GPUCache` | skipped if `chrome.exe` / `msedge.exe` is running; cookies, passwords, history untouched |
| Firefox cache | `%LOCALAPPDATA%\Mozilla\Firefox\Profiles\*\cache2` | skipped if `firefox.exe` is running |
| Windows Update cache | `C:\Windows\SoftwareDistribution\Download` | `wuauserv` stopped first, restarted afterwards if it was running; skipped if it will not stop |
| Error reports | `ProgramData\…\WER\ReportArchive`, `ReportQueue` (machine and user) | all files |
| DirectX shader cache | `%LOCALAPPDATA%\D3DSCache` | all files |
| Recycle Bin | all drives | emptied through `SHEmptyRecycleBin` (permanent) |

Empty sub-folders left behind inside these roots are removed. The roots themselves are kept.

## Performance tab

- **Startup apps** come from the HKCU/HKLM `Run` keys (including WOW6432Node) and the per-user and all-users Startup folders. Enabling or disabling writes the `Explorer\StartupApproved` value, the same mechanism Task Manager uses. The Run entries and shortcuts are never deleted. Changes are applied in one batch after a `.reg` backup and a restore point, and take effect at the next sign-in.
- **Power plan** shows the active plan and switches to Balanced or High performance via `powercfg /setactive`. High performance is hidden on many Modern Standby laptops, and the button is then disabled.
- **Top processes** lists the top 10 by RAM and by CPU over a 1-second sample. It is view only.

## Registry tab

The scan is conservative. It flags only:

1. **Orphaned uninstall entries** (HKLM, HKLM WOW6432Node, HKCU). The entry must have a `DisplayName`, its `UninstallString` executable must no longer exist, and its `InstallLocation` (if set) must no longer exist. MSI-managed entries (`WindowsInstaller=1`, `msiexec`), `SystemComponent=1` entries, `rundll32`/script hosts, relative paths and anything on a drive that is not currently present (USB disk, network share) are never flagged. **Fix:** delete that uninstall subkey.
2. **Broken Run entries** whose program is missing. Bare names are resolved only against `C:\Windows\System32` and `C:\Windows`; unknown bare names are not flagged. **Fix:** delete that value.
3. **Recent-items lists** (`RecentDocs`, `RunMRU`, `TypedPaths`). This is privacy cleanup with no performance effect. **Fix:** delete the values; the keys are kept.

Driver, COM/ActiveX and file-association keys are never scanned or changed.

### Backups before any registry change
Before **any** registry write (registry fixes and startup toggles), `RegistryChangeGuard` does the following:

1. It exports every affected key with `reg.exe export … /reg:64` to `%LOCALAPPDATA%\PCOptimizer\Backups\<timestamp>\NNN_<key>.reg`. A `manifest.txt` lists which file holds which key. If a key does not exist yet, it writes a `.reg` file that deletes the key on restore.
2. It creates a System Restore point through WMI (`SystemRestore.CreateRestorePoint`).
3. If an export fails, **nothing is changed**. If only the restore point fails (for example, System Protection is off), you are warned and must confirm a second time.

The writers (`RegistryCleaner.ApplyAsync`, `StartupManager.ApplyAsync`) require a `BackupToken`, and only the guard can create one. Any item whose key the token does not cover is skipped and logged.

> Windows creates at most one restore point per 24 hours by default (`SystemRestorePointCreationFrequency`). It may report success without creating a new point if one was made recently. The `.reg` backups are always created.

## Restoring a registry backup

- **In the app:** History tab → **Restore registry backup…** → pick a `.reg` file from the Backups folder → confirm. This runs `reg.exe import <file> /reg:64`.
- **Manually:** double-click the `.reg` file, or run `reg import "<file>"` from an elevated prompt.
- **Whole system:** Start → "Create a restore point" → **System Restore…** → pick the point named `PC Optimizer: …`.

The `manifest.txt` in each backup folder shows which file belongs to which key.

## Logs and history

- `%LOCALAPPDATA%\PCOptimizer\Logs\yyyy-MM-dd.log` records every action, applied and skipped (each deleted or skipped file, each registry change, service stop/start, backups, errors).
- `%LOCALAPPDATA%\PCOptimizer\history.json` holds the entries shown on the History tab.

## Deliberately not included

RAM "boosters", Prefetch wiping, disabling Defender / Windows Update / UAC, SSD defrag, driver/COM/file-association registry edits, telemetry, accounts, auto-update, scheduled cleaning and a tray icon. Most of these do nothing useful or cause harm.
