# Disk Detective

### Your development environment shouldn't eat your disk.

**Understand your disk. Reclaim your workspace.**

A developer-focused, native Windows storage analyzer that identifies where your disk space goes, monitors growth in real time, and helps you safely reclaim gigabytes from development environments — without breaking your setup.

[![Latest Release](https://img.shields.io/github/v/release/disturbedlord/DiskDetective?label=Download&color=2563eb)](https://github.com/disturbedlord/DiskDetective/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078d4)
![Stack](https://img.shields.io/badge/.NET%208-WPF%20%7C%20SQLite-512bd4)
![Offline](https://img.shields.io/badge/100%25%20offline-no%20admin%20required-16a34a)

![Disk Detective Overview](docs/screenshots/overview.png)

---

## Why Disk Detective?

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

> **A disk analyzer shows you where your storage went. Disk Detective helps you understand what that storage is for and what you can safely do about it.**

---

## Key Features

### Developer Storage Intelligence
- **Rebuildable vs. Valuable Data:** Automatically distinguishes safely rebuildable/re-downloadable artifacts across **Node.js / JS frameworks** (`node_modules`, `.next`, `.nuxt`, `.svelte-kit`, `.vite`, `.turbo`, `npm`/`pnpm`/`yarn`, Electron, Playwright/Cypress), **.NET** (`bin`/`obj`, NuGet), **Rust** (`.cargo`, `target`), **Go** (`go-build`, `go\pkg\mod`), **Java / JVM** (Maven `.m2`, Gradle, Ivy, SBT), **Python & AI/ML** (`pip`, `uv`, `.venv`, Conda, Ollama, HuggingFace, PyTorch, Whisper), **Flutter / Dart** (`Pub\Cache`, `.dart_tool`), **C / C++** (`vcpkg`, Conan, CMake), **PHP / Elixir** (`Composer`, `vendor`, `_build`), and **IDEs** (JetBrains, VS Code) — while keeping valuable or system data protected.
- **Stale Build Detection:** Flags build outputs unused for **> 3 months** and provides **copyable CLI rebuild/cleanup commands**.
- **Dynamic Application & Dev Environment Inspector:** Automatically surfaces whichever dev environments and virtual disks (Docker, WSL2 `.vhdx`, Rust, Go, JVM, Flutter, Node.js, .NET, Android Studio, Visual Studio, Ollama/AI, Python, C/C++, PHP) exist on your system, plus installed Windows apps.

![Application & Dev Environment Storage Inspector](docs/screenshots/applications-dev.png)

### Visual Exploration
- **Overview Storage Market Map:** Drive health cards (`Green` / `Amber` / `Red`) and a proportional treemap with `All Storage` and `Re-downloadable & Dev` modes.
- **Interactive Treemap & Disk Analyzer:** Drill down by folder hierarchy, file types, or rebuildable dev artifacts — with recursive in-place drill-down into rolled-up *"Other"* tiles, `Treemap | Table` views, and logical vs. allocated size comparison.
- **Global Search & Large Files:** Search across scanned drives with one-click presets, extension filters (including extensionless files), and stale-build filtering.

![Interactive Treemap](docs/screenshots/treemap.png)

### Safe Cleanup Manager
- **4-Tier Classification:** `Safe to Delete`, `Review Before Deleting`, `Protected` (blocked), and `Unknown`, plus custom user-defined rules.
- **Safety Safeguards:** Live disk & file-lock revalidation before deletion, Recycle Bin (default) or Permanent Delete, determinate live progress bar with active cancel support, and full Cleanup History.

![Cleanup Recommendations](docs/screenshots/cleanup.png)

### Continuous Monitoring & System Tray
- **Live Growth Monitor:** Standard-user `FileSystemWatcher` tracking real-time folder growth, hourly-bucketed storage timeline, Scan-to-Scan Diff treemap, and configurable low-space/high-usage/growth **Alerts**.
- **Process Activity Monitor:** Standard-user per-process disk I/O tracking (`GetProcessIoCounters`) with interactive treemap and table views.
- **System Tray Flyout:** Drive-health status badge, all-drives capacity bars, live **Top 5** growing folders (`Treemap | List`), independent `1h / 12h / 24h` time-range selector, and optional **Launch on Windows startup (minimized in System Tray)**.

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

1. Go to the [**Latest Release**](https://github.com/disturbedlord/DiskDetective/releases/latest) page.
2. Download `DiskDetective-v1.1.3-win-x64.zip` (self-contained Windows x64 — no separate .NET installation required).
3. Extract the zip and run `DiskDetective.exe`.

---

## Build from Source

**Prerequisites:** Windows 10/11 (x64) and [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# Build (Release)
dotnet build DiskDetective.sln -c Release

# Run automated tests (99 unit & integration tests)
dotnet test DiskDetective.sln -c Release

# Launch
Start-Process ".\src\DiskDetective.App\bin\Release\net8.0-windows\DiskDetective.exe"
```

### Local Data & Logs
- **Database:** `%LocalAppData%\DiskDetective\diskdetective.db`
- **Settings:** `%LocalAppData%\DiskDetective\settings.json`
- **Logs:** `%LocalAppData%\DiskDetective\logs\diskdetective-*.log`
