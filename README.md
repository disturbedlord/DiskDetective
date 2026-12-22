# PruneBox

### Understand your dev storage. Prune it safely.

A developer-focused, native Windows storage analyzer that identifies where your disk space goes, monitors growth in real time, and helps you safely reclaim gigabytes from development environments — without breaking your setup.

[![Latest Release](https://img.shields.io/github/v/release/disturbedlord/PruneBox?label=Download&color=2563eb)](https://github.com/disturbedlord/PruneBox/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078d4)
![Stack](https://img.shields.io/badge/.NET%208-WPF%20%7C%20SQLite-512bd4)
![Offline](https://img.shields.io/badge/100%25%20offline-no%20admin%20required-16a34a)

![PruneBox Overview](docs/screenshots/overview.png)

---

## Why PruneBox?

Traditional disk analyzers answer:
- *Which folder is the biggest?*
- *Which files are the largest?*
- *How much free space is left?*

But developers need answers to different questions:
- *Can I safely delete this `node_modules` folder?*
- *Is this `.NET` `bin`/`obj` directory just rebuildable output?*
- *How much space are Docker images, WSL2 virtual disks, and package caches silently consuming?*
- *Which build artifacts haven't been touched in months?*
- *Can I recover 20 GB right now without breaking my development environment?*
- *Why is my drive filling up again?*

> **A disk analyzer shows you where your storage went. PruneBox helps you understand what that storage is for and what you can safely do about it.**

---

## Key Features

### Developer Storage Intelligence
- **Rebuildable vs. Valuable Data:** Automatically distinguishes safely rebuildable/re-downloadable artifacts across **Node.js / JS frameworks** (`node_modules`, `.next`, `.nuxt`, `.svelte-kit`, `.vite`, `.turbo`, `npm`/`pnpm`/`yarn`, Electron, Playwright/Cypress), **.NET** (`bin`/`obj`, NuGet), **Rust** (`.cargo`, `target`), **Go** (`go-build`, `go\pkg\mod`), **Java / JVM** (Maven `.m2`, Gradle, Ivy, SBT), **Python & AI/ML** (`pip`, `uv`, `.venv`, Conda, Ollama, HuggingFace, PyTorch, Whisper), **Flutter / Dart** (`Pub\Cache`, `.dart_tool`), **C / C++** (`vcpkg`, Conan, CMake), **PHP / Elixir** (`Composer`, `vendor`, `_build`), and **IDEs** (JetBrains, VS Code) — while keeping valuable or system data protected.
- **Stale Build Detection:** Flags build outputs unused for **> 3 months** and provides **copyable CLI rebuild/cleanup commands**.
- **Dynamic Dev Environment Inspector:** Automatically surfaces whichever dev environments, AI/LLM runtimes, virtual disks (`Docker`, `WSL2` `.vhdx`), and browsers exist on your system — with copyable CLI cleanup/compaction commands.
- **Quick Dev Scan:** Instant 2-second scan of known Windows dev caches, Temp folders, and top-level project build folders across `C:` and secondary drives (e.g. `D:`) — without waiting for a full drive scan.

![Dev Environments Storage Inspector](docs/screenshots/applications-dev.png)

### Visual Exploration
- **Overview Storage Market Map:** Drive health cards (`Green` / `Amber` / `Red`), a proportional treemap defaulting to `Re-downloadable & Dev` (plus `All Storage`), and one-click **Quick Dev Scan**.
- **Unified Explore View (`Treemap | Folder Tree | Large Files & Search`):** Drill down by folder hierarchy, file types, or rebuildable dev artifacts — with recursive in-place drill-down into rolled-up *"Other"* tiles, logical vs. allocated size comparison, global search presets, and right-click context menus everywhere.

![Interactive Treemap](docs/screenshots/treemap.png)

### Safe Cleanup Manager
- **4-Tier Classification:** `Safe to Delete`, `Review Before Deleting`, `Protected` (blocked), and `Unknown`, plus custom user-defined rules.
- **Safety Safeguards:** Live disk & file-lock revalidation before deletion, Recycle Bin (default) or Permanent Delete, determinate live progress bar with active cancel support, and full Cleanup History.

![Cleanup Recommendations](docs/screenshots/cleanup.png)

### Continuous Monitoring & System Tray
- **Unified Growth Monitor (`Live | Diff | Alerts`):** Standard-user `FileSystemWatcher` tracking real-time folder growth with per-process attribution in the live treemap, clickable **Top Growing Types**, Scan-to-Scan Diff treemap, and configurable low-space/high-usage/growth **Alerts**.
- **System Tray Mini Dashboard:** Drive-health status badge, all-drives capacity bars, live **Top 5** growing folders (`Treemap | List`), independent `1h / 12h / 24h` time-range selector, clickable **Alerts** tab with instant dismiss, **Pin to screen** + draggable header, modern right-click menu, and optional **Launch on Windows startup (minimized in System Tray)**.
- **Streamlined 6-Tab Native UI:** Borderless native Windows chrome across **Overview**, **Explore**, **Cleanup**, **Dev Environments**, **Growth Monitor**, and **Settings** (including Scan History and on-demand **Check for Updates**).

![System Tray Live Growth Flyout](docs/screenshots/tray-flyout.png)

---

## Built Native. Built Private.

Built with **C#, WPF, .NET 8 (LTS), CommunityToolkit.Mvvm, and SQLite (Dapper)**.

- **100% Native Windows App:** Fast, lightweight, in-process desktop architecture with direct Windows API integration.
- **100% Offline:** All scan trees, classifications, cleanup history, and growth snapshots stay local in SQLite.
- **Least-Privilege:** Runs completely in standard user mode — no administrator prompts or kernel drivers required.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full architecture, Windows API details, and database schema.

---

## Download & Run

1. Go to the [**Latest Release**](https://github.com/disturbedlord/PruneBox/releases/latest) page.
2. Download the latest release zip (self-contained Windows x64 — no separate .NET installation required).
3. Extract the zip and run `PruneBox.exe`.

---

## Build from Source

**Prerequisites:** Windows 10/11 (x64) and [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# Build (Release)
dotnet build PruneBox.sln -c Release

# Run automated tests (99 unit & integration tests)
dotnet test PruneBox.sln -c Release

# Launch
Start-Process ".\src\DiskDetective.App\bin\Release\net8.0-windows\PruneBox.exe"
```

### Local Data & Logs
- **Database:** `%LocalAppData%\PruneBox\prunebox.db`
- **Settings:** `%LocalAppData%\PruneBox\settings.json`
- **Logs:** `%LocalAppData%\PruneBox\logs\prunebox-.log`
