# Disk Detective — Architecture

Disk Detective is a **fully native Windows desktop application** built with WPF, C#, .NET 8 (LTS), and SQLite. Everything runs **in-process** with zero web servers, REST APIs, SignalR, browser dependencies, or cloud accounts.

## 1. Layer Architecture

```mermaid
flowchart TD
    V["WPF Views (XAML, Themes, Converters)"] --> VM["ViewModels (CommunityToolkit.Mvvm)"]
    VM --> IF["Core Service Interfaces (IDiskScanner, IScanCoordinator, IStorageStatisticsService, ...)"]
    IF --> SC["DiskDetective.Scanner (Streaming FileSystemEnumerable Scanner)"]
    IF --> IN["DiskDetective.Infrastructure (Win32 APIs, SQLite/Dapper, ScanCoordinator, Settings)"]
    SC --> WIN["Windows Filesystem APIs"]
    IN --> WIN
    IN --> DB["SQLite (WAL + Incremental Vacuum)"]
```

### Dependency Rules
- **`DiskDetective.Core`** (`net8.0`): Pure domain models, enums, interfaces, `PauseToken`, `PathUtil`, `StorageCategoryResolver`. Zero external NuGet packages and zero OS/WPF/DB dependencies.
- **`DiskDetective.Scanner`** (`net8.0`): Streaming recursive filesystem scanner depending only on `Core` and `Microsoft.Extensions.Logging.Abstractions`.
- **`DiskDetective.Infrastructure`** (`net8.0-windows`): Win32 P/Invoke (`kernel32.dll`), SQLite persistence (`Microsoft.Data.Sqlite` + `Dapper`), JSON settings, and `ScanCoordinator`.
- **`DiskDetective.App`** (`net8.0-windows`, WPF): Views, ViewModels, themes (`Colors.Dark.xaml` / `Colors.Light.xaml`), DI host (`Microsoft.Extensions.Hosting`), and structured logging (`Serilog`).
- **`DiskDetective.Tests`** (`net8.0-windows`, xUnit): Unit, integration, and opt-in real-drive smoke tests.

## 2. NuGet Packages

| Project | Package | Version | Purpose |
| :--- | :--- | :--- | :--- |
| Scanner, Infrastructure | `Microsoft.Extensions.Logging.Abstractions` | `8.0.2` | Structured logging without coupling to a sink |
| Infrastructure | `Microsoft.Data.Sqlite` | `8.0.11` | High-speed local SQLite database with prepared commands |
| Infrastructure | `Dapper` | `2.1.35` | Lightweight mapping for non-bulk SQL queries |
| App | `CommunityToolkit.Mvvm` | `8.3.2` | `ObservableObject`, `[ObservableProperty]`, `[RelayCommand]` |
| App | `Microsoft.Extensions.Hosting` | `8.0.1` | Generic Host dependency injection and app lifecycle |
| App | `Serilog.Extensions.Hosting` | `8.0.0` | Serilog integration into Generic Host |
| App | `Serilog.Sinks.File` / `Formatting.Compact` | `6.0.0` / `3.0.0` | Rolling daily compact-JSON file logs |
| Tests | `xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`, `coverlet.collector` | `2.5.3` / `17.8.0` / `6.0.0` | Automated unit and integration tests |

*(Note: LiveCharts2 is intentionally deferred to Phase 2 so Phase 1 stays lean.)*

## 3. Windows API Dependencies & Limitations

| API / Mechanism | Purpose | Admin Required? | Windows Version | Failure Behavior & Limitations |
| :--- | :--- | :--- | :--- | :--- |
| `DriveInfo.GetDrives()` | Drive list, capacity, free space, FS type | No | Win 10/11 | Not-ready drives report zeros; skipped cleanly |
| `FileSystemEnumerable<T>` (`FindFirstFileEx`) | Streaming enumeration without per-file `FileInfo` allocations | No | Win 10/11 | Access-denied errors caught per directory; partial results retained |
| `FileAttributes.ReparsePoint` | Detect junctions, symlinks, mount points | No | Win 10/11 | Never traversed — avoids infinite loops & double-counting |
| Cloud placeholder attributes (`Offline`, `RecallOnOpen`, `RecallOnDataAccess`) | Detect OneDrive / cloud-only files | No | Win 10/11 | Never opened; avoids triggering downloads; `allocated = 0` (`Estimated`) |
| `GetCompressedFileSizeW` (`kernel32.dll`) | Exact on-disk size for compressed/sparse files | No | Win 10/11 | On error returns `INVALID_FILE_SIZE` + Win32 error; falls back to `Unavailable` |
| `GetDiskFreeSpaceW` (`kernel32.dll`) | Volume cluster size for allocation rounding | No | Win 10/11 | Fallback to `0` (`Unavailable`) if denied or unsupported FS |
| `GetFileInformationByHandle` (`kernel32.dll`) | Hard-link deduplication (`VolumeSerial`, `FileIndex`, `NumberOfLinks`) | No | Win 10/11 | Slow if run on every file; default mode checks `WindowsDirectoryOnly` |
| `DeviceIoControl` (`IOCTL_STORAGE_QUERY_PROPERTY`, `StorageDeviceSeekPenaltyProperty`) | SSD vs. HDD detection | No (access `0`) | Win 10/11 | USB bridges / RAID / VHD may fail; safely falls back to `Unknown` |
| *Planned (Phase 4)*: `SHFileOperationW` / `IFileOperation` | Move eligible items to Recycle Bin | Only for elevated paths | Win 10/11 | Never force-deletes locked files |
| *Planned (Phase 6)*: USN Change Journal (`FSCTL_QUERY/READ_USN_JOURNAL`) | Incremental change tracking / rescan | **Yes (Admin)** | NTFS/ReFS | Degrades to `FileSystemWatcher` + snapshots when non-admin |
| *Planned (Phase 6)*: `FileSystemWatcher` | Non-admin directory notifications | No | Win 10/11 | Buffer overflows during bursts; no process attribution |
| *Planned (Phase 7)*: ETW Kernel File I/O (`TraceEvent`) | Process-level write attribution | **Yes (Admin)** | Win 10/11 | Lazy/cached writes often attributed to `System` (PID 4); confidence shown |
| *Planned (Phase 6)*: Windows Toast Notifications | Low-space / growth alerts | No | Win 10/11 | Shown in-app + native toast where registered |

## 4. Database Schema

Database path: `%LocalAppData%\DiskDetective\diskdetective.db` (`WAL` mode, `auto_vacuum = INCREMENTAL`, `foreign_keys = ON`).

### Implemented (Schema V1–V6)
- **`drives`**: `id`, `drive_letter` (UNIQUE NOCASE), `volume_name`, `total_bytes`, `free_bytes`, `file_system`, `drive_type`, `media_type`, `last_scanned_at`, `updated_at`
- **`scan_sessions`**: `id`, `drive_id` (FK), `root_path`, `started_at`, `completed_at`, `status`, `total_files`, `total_directories`, `total_bytes_scanned`, `total_allocated_bytes`, `error_count`, `skipped_count`, `duration_ms`, `files_per_second`, `directories_per_second`, `drive_total_bytes`, `drive_free_bytes`, `large_file_threshold_bytes`, `has_details`, `options_json`, `error_message`
- **`file_entries`**: `id`, `scan_session_id` (FK CASCADE), `entry_id`, `parent_entry_id`, `full_path`, `name`, `extension`, `is_directory`, `logical_size`, `allocated_size`, `allocated_source`, `file_count`, `subdirectory_count`, `direct_file_count`, `direct_file_bytes`, `created_at` (Unix ms), `modified_at` (Unix ms), `attributes`, `flags`, `classification`, `confidence`
  - **Schema V2 index:** `ix_file_entries_allocated(scan_session_id, is_directory, allocated_size DESC)` for fast prioritized artifact queries across millions of entries.
- **`folder_snapshots`** (**Schema V3**): `(scan_session_id, full_path)`, `name`, `allocated_size`, `logical_size`, `file_count`, `modified_at` — compact per-scan snapshot of directories ≥ 10 MB (~300 KB/scan). Retained across scans even after `file_entries` are pruned, powering the **Growth Monitor** scan-to-scan diff. Backfilled automatically on migration from any completed scan where `has_details = 1`.
  - **Schema V3 index:** `ix_folder_snapshots_session_size(scan_session_id, allocated_size DESC)`
- **`scan_issues`**: `id`, `scan_session_id` (FK CASCADE), `path`, `kind`, `message`, `occurred_at` (capped at 10,000 rows per scan)
- **`scan_extension_stats`**: `(scan_session_id, extension)`, `file_count`, `logical_bytes`, `allocated_bytes`
- **`scan_category_stats`**: `(scan_session_id, category)`, `file_count`, `logical_bytes`, `allocated_bytes`

- **`classification_rules`** (**Schema V4**): `rule_id` (PK), `name`, `description`, `category`, `pattern_kind`, `pattern`, `required_parent_path`, `min_age_days`, `applies_to_dirs`, `applies_to_files`, `can_delete_directly`, `confidence`, `reason`, `consequences`, `recommended_action`, `suggested_command`, `is_built_in`, `is_enabled`, `priority` — seeded with built-in rules; persists enable/disable state and user-defined scoped rules.
- **`scan_classifications`** (**Schema V4**): `(scan_session_id, entry_id)`, `parent_entry_id`, `full_path`, `name`, `extension`, `is_directory`, `logical_size`, `allocated_size`, `file_count`, `modified_at`, `classification`, `confidence`, `rule_id`, `rule_name`, `reason`, `consequences`, `recommended_action`, `suggested_command`, `can_delete_directly`, `is_stale_build`, `days_since_modified`, `classified_at`.
  - **Schema V4 indexes:** `ix_scan_class_session_cat_size(scan_session_id, classification, allocated_size DESC)`, `ix_scan_class_session_stale(scan_session_id, is_stale_build, allocated_size DESC)`.

- **`cleanup_history`** (**Schema V5**): `id` (PK), `batch_id`, `scan_session_id`, `full_path`, `name`, `is_directory`, `target_bytes`, `freed_bytes`, `classification`, `action`, `status`, `message`, `executed_at`.
  - **Schema V5 index:** `ix_cleanup_history_executed_at(executed_at DESC)`.

- **`application_storage`** (**Schema V6**): `id` (PK), `scan_session_id` (FK CASCADE), `application_name`, `kind`, `publisher`, `version`, `entry_id`, `path`, `role`, `allocated_bytes`, `logical_bytes`, `file_count`, `modified_at`, `is_virtual_disk`, `is_directory`, `cleanup_possibility`, `recommended_method`, `suggested_command`, `virtual_disk_guidance`, `last_scanned_at`.
  - **Schema V6 index:** `ix_app_storage_session_app(scan_session_id, application_name)`.

### Planned (Schema V7+)
- `storage_snapshots` (Phase 6): periodic drive used/free timeline
- `file_change_events` (Phase 6): USN / watcher change log with retention
- `process_activity` (Phase 7): ETW write attribution aggregates with confidence

## 5. Service Interfaces

### Phase 1–5 (Implemented in `DiskDetective.Core.Interfaces`)
- `IDriveDiscoveryService`
- `IDiskScanner` / `IScanSink` / `IScanWriter`
- `IFileAllocationInfo`
- `IScanCoordinator`
- `IScanRepository`
- `IStorageStatisticsService`
- `IScanHistoryService`
- `ISettingsService`
- `IDatabaseMaintenance`
- `IFileClassificationService` / `IClassificationRule` (`ClassificationEngine`)
- `ICleanupService` (`WindowsCleanupService` + `CleanupPathValidator` + `SHFileOperationW` Recycle Bin support)
- `IApplicationDiscoveryService` / `IInstalledAppsProvider` (`RegistryInstalledAppsProvider` + `ApplicationStorageAnalyzer`)

### Planned Future Interfaces (Docs Only)
```csharp
public interface IDiskMonitoringService
{
    Task StartAsync(IReadOnlyCollection<string> roots, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    void Pause();
    void Resume();
}

public interface IProcessActivityService
{
    Task<IReadOnlyList<ProcessActivitySummary>> GetActivityAsync(DateTimeOffset since, CancellationToken ct = default);
}

public interface IApplicationDiscoveryService
{
    Task<IReadOnlyList<ApplicationStorageInfo>> DiscoverAsync(long scanId, CancellationToken ct = default);
}
```

## 6. Storage & Retention Strategy
- **Large-file threshold (default `1 MiB`)**: All directories are stored, but only files ≥ threshold are inserted individually into `file_entries`. Smaller files are still accurately summed into directory totals, `direct_file_count`, `direct_file_bytes`, category stats, and extension stats. This keeps a full `C:\` scan database compact (typically tens of MB instead of 300–500 MB) on low-space drives.
- **Retention**: By default, only the **latest 1 completed detailed scan per drive** retains `file_entries` and `scan_issues`. Older sessions remain permanently in `scan_sessions` with their category/extension summary stats **and** their compact `folder_snapshots` (≥ 10 MB folders only) so **Growth Monitor** can always compare Latest vs. Previous scans.

## 7. Known Limitations
1. **.NET 8 vs .NET 10**: This machine has **.NET 8.0.400 (LTS)** x64 installed; upgrading to .NET 10 later only requires updating `<TargetFramework>`.
2. **Unaccounted space**: Used space reported by NTFS (`Total - Free`) often exceeds scanned allocated space due to protected system files, System Volume Information, shadow copies, MFT metadata, and other users' profiles when running non-elevated. Overview explicitly displays this difference as **Unaccounted**.
3. **Hard-link attribution**: Under parallel directory scanning, which link is counted as the first occurrence (owning the bytes) is non-deterministic. Default mode checks hard links only under `C:\Windows` (where WinSxS dominates).
4. **Allocated size for small files**: Cluster-aligned rounding (`Estimated`) may overstate NTFS MFT-resident files (< ~700 bytes).
5. **Incremental rescanning**: Deferred to Phase 6 (requires USN Change Journal). Phase 1 rescans run a full traversal.
6. **Heuristic categories**: `StorageCategoryResolver` maps paths heuristically (e.g., `node_modules`, Docker/WSL, `*.vhdx`).

## 8. Prioritized Re-downloadable & Rebuildable Artifacts

Disk Detective prioritizes surfacing **anything that can be re-downloaded or rebuilt from the internet or source code** so low-space drives can recover gigabytes without risking personal data:

1. **Tier 1 — Re-downloadable Package & Tool Caches (`RedownloadableCache`)**: `npm-cache`, `.npm`, `.pnpm-store`, `Yarn\Cache`, `.yarn\cache`, `.bun\install\cache`, `pip\cache`, `uv\cache`, `conda\pkgs`, `.nuget\packages`, `NuGet\v3-cache`, `NuGet\http-cache`, `.gradle\caches`, `.gradle\wrapper\dists`, `.m2\repository`, `.cargo\registry`, `.cargo\git`, `go\pkg\mod`, `Pub\Cache`, `.ollama\models`, `.cache\huggingface`, `ms-playwright`, `ProgramData\Microsoft\VisualStudio\Packages` (managed via VS Installer).
2. **Tier 2 — Reinstallable Project Dependencies (`ReinstallableDependencies`)**: project `node_modules` (explicitly excluding global `AppData\Roaming\npm\node_modules`, `.vscode\extensions`, `.cursor\extensions`, `AppData\Local\Programs`, and `Program Files`).
3. **Tier 3 — Rebuildable Outputs & Virtual Environments (`RebuildableOutput`)**: React/Web build caches (`.next`, `.nuxt`, `.svelte-kit`, `.astro`, `.vite`, `.parcel-cache`, `.turbo`, `.angular`, `.expo`), `.dart_tool`, Python `.venv`/`venv`/`__pycache__`/`.pytest_cache`/`.mypy_cache`/`.ruff_cache`, and paired `.NET` `bin` + `obj` sibling folders (excluding `AppData`, `ProgramData`, `.local`, `Android\Sdk`, and `Steam\bin`).
4. **Tier 4 — Container / WSL2 Virtual Disks (`ContainerVirtualDisk`, Compact-Only)**: Docker Desktop / WSL2 `.vhdx` and `.vhd` files outside `Program Files` / `Windows`. Never delete manually; prune inside container/WSL then compact via `wsl --shutdown` + `Optimize-VHD`.
5. **Disposable Temp & Crash Dumps (`DisposableTemp`)**: `%LocalAppData%\Temp`, `C:\Windows\Temp`, `%LocalAppData%\CrashDumps`, `C:\Windows\Minidump`.

### False-Positive Safety Rules & Deduplication
- Never flags paths inside `C:\Program Files` or `C:\Program Files (x86)` (e.g., `Steam\bin`, `Program Files\WSL\system.vhd`).
- Never flags paths inside `C:\Windows` except `Temp` and `Minidump`.
- Only flags `.NET` `bin`/`obj` when both sibling directories exist under the same parent.
- Deduplicates nested matches: when a more specific descendant accounts for ≥ 70% of a matched ancestor's allocated size (e.g., `ext4.vhdx` inside `wsl`, or `.nuget\packages` inside `.nuget`), the specific descendant is kept; otherwise the outer ancestor is kept and descendants dropped.
- **Stale Build Recommendations (> 3 Months / 90 Days)**: Build and dependency folders (`node_modules`, `.next`, `.vite`, `.NET` `bin`/`obj`, `.venv`, `.dart_tool`, etc.) whose latest subtree modification timestamp is ≥ 90 days old are flagged with `IsStaleBuild = true` (`STALE (>3 MO)`) and surfaced in cleanup recommendations, Overview alerts, and the **Stale Builds (> 3 mo)** preset.
- **Suggested Rebuild / Redownload Commands**: Wherever applicable, matched artifacts provide a copyable CLI command (`npm install`, `npm run build`, `npm cache clean --force`, `pnpm store prune`, `dotnet build`, `dotnet nuget locals all --clear`, `pip cache purge`, `uv cache clean`, `gradlew build`, `cargo build`, `flutter pub get`, `wsl --shutdown`, etc.).

## 9. Phase Roadmap
1. **Phase 1 (Complete):** Native WPF shell, DI, SQLite, drive discovery, streaming recursive scanner, folder browser, large files, scan history, settings, automated tests.
2. **Phase 2 (Complete):** Full interactive **Treemap** page (Folder Hierarchy drill-down, File Types, Re-downloadable & Dev), pure-WPF vector **DonutChartControl**, **Global Search & Filter Presets** (including **Stale Builds > 3 mo** and copyable rebuild/redownload commands), **Growth Monitor (Scan-to-Scan Diff)** using compact `folder_snapshots` (Schema V3) with root-cause leaf deduplication, and Overview command/stale integration.
3. **Phase 3:** Rule-based Deletability Intelligence Engine (`Safe`, `Review`, `Protected`, `Unknown`) and rule management UI.
4. **Phase 4:** Cleanup Manager (scope validation, lock checks, Recycle Bin, preview, confirmation, audit history).
5. **Phase 5:** Application Storage Inspector (installed apps, Docker, WSL/VHDX, Node.js, .NET, Android Studio, Visual Studio, Ollama).
6. **Phase 6:** Continuous Disk Growth Monitor (USN Change Journal + `FileSystemWatcher` + snapshots + toast alerts).
7. **Phase 7:** Process-Level Disk Activity Attribution (ETW kernel File I/O with confidence ratings).
