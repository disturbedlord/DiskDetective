# Disk Detective

**Disk Detective** is a native Windows desktop disk space analyzer built with **WPF, C#, .NET 8 (LTS), and SQLite**. All scanning, storage, and UI run **in-process** — no web server, browser, REST API, SignalR, or cloud account required.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full architecture, Windows API table, database schema, service interfaces, and roadmap.

## Status: Phase 5 (Application Storage Inspector)

### Implemented in Phases 1–5
- **Pages:** Overview, **Cleanup Recommendations / Cleanup Manager** (Candidates + History + Rules with live lock revalidation & Recycle Bin support), **Applications** (registry-correlated installed apps & prioritized dev environments: Docker, WSL2/VHDX, Node.js, .NET, Android Studio, Visual Studio, Ollama, Python with virtual-disk compaction guidance & copyable CLI commands), Disk Analyzer, **Treemap**, **Growth Monitor**, **Search & Large Files**, Scan History, Settings.
- **Prioritized Re-downloadable & Rebuildable Detection:** Automatically surfaces React/Node (`node_modules`, `.next`, `.vite`, `npm-cache`, `pnpm`), Python (`pip\cache`, `uv\cache`, `.venv`), `.NET` (`.nuget\packages`, paired `bin`+`obj`, VS `Packages`), Java/Android (`.gradle`), Rust/Go/Dart, AI model/browser caches, Temp/Crash Dumps, and Docker/WSL2 `.vhdx` (compact-only) while guarding against false positives (`Steam\bin`, global `npm`, VS Code extensions, `Program Files\WSL\system.vhd`).

## Prerequisites
- Windows 10 or 11 (x64)
- .NET 8 SDK (x64) — on this machine located at `C:\Program Files\dotnet\dotnet.exe`

## Build, Run & Test

```powershell
# Build (Release)
"C:\Program Files\dotnet\dotnet.exe" build D:\Projects\DiskDetective\DiskDetective.sln -c Release

# Run automated tests
"C:\Program Files\dotnet\dotnet.exe" test D:\Projects\DiskDetective\DiskDetective.sln -c Release

# Launch the desktop app
Start-Process "D:\Projects\DiskDetective\src\DiskDetective.App\bin\Release\net8.0-windows\DiskDetective.exe"
```

### Opt-in Real Drive Smoke Test (Read-Only)
```powershell
$env:DISKDETECTIVE_REAL_SCAN = "C:\"
"C:\Program Files\dotnet\dotnet.exe" test D:\Projects\DiskDetective\DiskDetective.sln -c Release --filter FullyQualifiedName~RealDriveSmokeTests --logger "console;verbosity=detailed"
```

## Data & Logs
- Database: `%LocalAppData%\DiskDetective\diskdetective.db`
- Settings: `%LocalAppData%\DiskDetective\settings.json`
- Logs (compact JSON, daily rolling): `%LocalAppData%\DiskDetective\logs\diskdetective-*.log`
