# Disk Detective (`v1.1.3`)

**Disk Detective** is a native Windows desktop disk space analyzer built with **WPF, C#, .NET 8 (LTS), CommunityToolkit.Mvvm, and SQLite (Dapper)**. All scanning, monitoring, classification, cleanup, and UI run **100% in-process** — no web server, browser, REST API, SignalR, cloud service, or administrator privileges required.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full architecture, Windows API table, database schema, and service interfaces.

---

## Core Modules (All 7 Phases Implemented)

- **Overview:** Drive health cards (`Green` / `Amber` / `Red`), proportional **Storage Market Map** treemap (`All Storage` & `Re-downloadable & Dev` modes), recoverable space summary, and dismissible recent alerts.
- **Disk Analyzer:** Virtualized, sortable directory browser with breadcrumb navigation, logical vs. allocated disk size, file counts, and Explorer integration.
- **Treemap:** Full-page interactive treemap with `Folder Hierarchy`, `File Types`, and `Rebuildable Dev` modes, donut distribution chart, and category/extension filtering.
- **Cleanup Recommendations:** Rule-based Deletability Intelligence Engine (`Safe to Delete`, `Review Before Deleting`, `Protected`, `Unknown`), live pre-delete lock/path revalidation, Recycle Bin or permanent delete, Cleanup History, and Rules inspector.
- **Growth Monitor:** Continuous `FileSystemWatcher` + periodic SQLite storage snapshots, hourly-bucketed storage timeline chart, live growth treemap/table, and scan-to-scan diff.
- **Alerts:** Dedicated sidebar tab for configuring low-space, high-usage, and rapid-growth thresholds and reviewing/acknowledging alert history.
- **Process Activity:** Live per-process disk write monitor (`Bytes Written`, `Write Ops`, treemap & table views, persisted history) running in standard user mode via `GetProcessIoCounters`.
- **Applications:** Registry-correlated installed applications + specialized dev environment storage inspector (Docker, WSL2/VHDX, Node.js, .NET, Android Studio, Visual Studio, Ollama, Python).
- **Large Files & Search:** Global search across scanned drives with size/date/category/extension filters and presets.
- **Scan History & Settings:** Scan performance metrics, theme toggle, excluded folders, HDD tuning, tray configuration, and async SQLite database compaction.

---

## Design Changes & Additions (vs. Original Specification)

### Architectural & Design Changes (Divergences from Original Spec)
1. **Fully Native WPF In-Process Architecture (No Web Stack):** Replaced the original React + ASP.NET Core Web API + REST + SignalR + localhost server design with a standalone native **WPF + .NET 8** desktop app communicating via in-process service interfaces, `IProgress<T>`, and events.
2. **Process Activity Uses Standard-User `GetProcessIoCounters` Only (ETW Removed):** Originally specified ETW Kernel FileIO (requiring Administrator privileges). ETW and the `Restart as Administrator` elevation flow were removed because standard-user Windows Process I/O Counters (`GetProcessIoCounters`) are sufficient and keep the app 100% least-privilege with zero admin prompts and no `TraceEvent` dependency.
3. **Alerts Promoted to a Dedicated Top-Level Sidebar Tab:** Moved **Alerts & Thresholds** out of Growth Monitor's sub-tabs into its own dedicated **Alerts** sidebar navigation tab.
4. **Treemap Set as Default View Everywhere:** Wherever a `Treemap | Table` toggle exists (`Growth Monitor → Live`, `Growth Monitor → Diff`, `Process Activity`, and `Tray Flyout`), **Treemap** is now the default view instead of Table.

### Newly Added Features (Beyond Original Spec)
- **Prioritized Re-downloadable & Rebuildable Dev Artifacts:** Automatically highlights folders that can be safely rebuilt or re-downloaded (React/Node `node_modules`, `.next`, `.vite`, `npm`/`pnpm`/`yarn` caches, `.NET` `bin`/`obj`/NuGet, Python `.venv`/`pip`/`uv`, Android `.gradle`, Docker/WSL2 `.vhdx` compact-only guidance), flags **stale builds unused for > 3 months**, and suggests **copyable CLI rebuild/cleanup commands**.
- **Recursive In-Place Treemap Drill-Down for "Other" Roll-Ups:** Double-clicking any rolled-up `Other` / `Remaining` tile across **Overview**, **Treemap**, and **Process Activity** zooms recursively into its contents in-place with a multi-level `← Back` breadcrumb stack and a `Treemap | Table` toggle (with search & direct Explorer/Inspect actions).
- **System Tray Icon & Real-Time Mini-Treemap Flyout:** Drive-health colored tray icon (`Minimize to Tray`) with a live-updating flyout showing all drives, a real-time mini-treemap / top-5 list, a configurable **`1h / 12h / 24h` live growth window** in Settings, and live disk reconciliation so deleted or temp-renamed (`.crdownload`) files immediately drop out of growth totals.
- **Quick Cleanup Bulk-Selection Shortcuts:** Added **`Select All Stale`** and **`Select All`** buttons alongside **`Select All Safe`** and **`Clear`** in the Cleanup action bar (Protected and Unknown items remain strictly unselectable).
- **Performance & Safety Controls in Settings:**
  - **Fast HDD Mode** (`SkipCompressionQueriesOnHdd`) + guidance recommending 1 thread on spinning HDDs.
  - **Hide Disk Detective from Monitoring** (`HideSelfFromMonitoring`, enabled by default) to exclude the app's own PID and runtime directory from Process Activity and live monitoring.
  - **Async WAL-Truncating Database Compaction** (`PRAGMA wal_checkpoint(TRUNCATE); VACUUM;`) with explanatory documentation of why local SQLite storage is used.
- **Desktop UX Polish:** Light/Dark theme toggle, custom theme-aware pill scrollbars, `Shift + MouseWheel` horizontal scrolling on all DataGrids, column sort direction indicators (`▲`/`▼`), searchbar placeholders, custom themed confirmation dialogs (`ModernDialogWindow`), theme-aware toast notifications, and background-deferred sidebar switching.

---

## Prerequisites
- Windows 10 or 11 (x64)
- .NET 8 SDK (x64) — e.g. `C:\Program Files\dotnet\dotnet.exe`

## Build, Run & Test

```powershell
# Build (Release)
"C:\Program Files\dotnet\dotnet.exe" build D:\Projects\DiskDetective\DiskDetective.sln -c Release

# Run automated tests (99 unit & integration tests)
"C:\Program Files\dotnet\dotnet.exe" test D:\Projects\DiskDetective\DiskDetective.sln -c Release

# Launch the desktop app
Start-Process "D:\Projects\DiskDetective\src\DiskDetective.App\bin\Release\net8.0-windows\DiskDetective.exe"
```

## Data & Logs
- Database: `%LocalAppData%\DiskDetective\diskdetective.db`
- Settings: `%LocalAppData%\DiskDetective\settings.json`
- Logs (compact JSON, daily rolling): `%LocalAppData%\DiskDetective\logs\diskdetective-*.log`
