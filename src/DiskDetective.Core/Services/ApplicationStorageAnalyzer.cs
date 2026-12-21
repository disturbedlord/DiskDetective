using DiskDetective.Core.Models;

namespace DiskDetective.Core.Services;

/// <summary>
/// Pure, unit-testable analyzer correlating scanned filesystem entries and optional
/// installed-app registry registrations into deduplicated <see cref="ApplicationStorageProfile"/>s.
/// Prioritizes development environments (Docker, WSL/VHDX, Node.js, .NET, Android Studio,
/// Visual Studio, Ollama, Python) with safe cleanup &amp; virtual-disk compaction guidance.
/// </summary>
public static class ApplicationStorageAnalyzer
{
    private const long MinDiscoveredFolderBytes = 50L * 1024 * 1024; // 50 MB for generic vendor folders

    private static readonly HashSet<string> GenericRootNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "Common Files", "WindowsPowerShell", "Internet Explorer", "Windows Mail",
        "Windows Media Player", "Windows Multimedia Platform", "Windows NT",
        "Windows Photo Viewer", "Windows Portable Devices", "Windows Sidebar",
        "WindowsApps", "ModifiableWindowsApps", "Uninstall Information",
        "Temp", "Packages", "Microsoft", "Package Cache", "D3DSCache", "ConnectedDevicesPlatform",
        "CrashDumps", "Publishers", "Comms", "PeerDistRepub", "PlaceholderTileLogoFolder",
        "Programs", "Docker", "Android", "Google", "Mozilla", "BraveSoftware", "pip", "uv", "pnpm", "Yarn", "NuGet"
    };

    private static readonly HashSet<string> WebBuildDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".next", ".nuxt", ".svelte-kit", ".astro", ".vite", ".parcel-cache", ".turbo", ".angular", ".expo"
    };

    public static IReadOnlyList<ApplicationStorageProfile> Analyze(
        IReadOnlyList<EntryView> candidates,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? buildOutputSiblings,
        IReadOnlyList<InstalledAppRegistration> installedApps)
    {
        var buckets = new Dictionary<string, ProfileBuilder>(StringComparer.OrdinalIgnoreCase);
        var claimedPaths = new List<string>();

        ProfileBuilder GetOrCreate(
            string name,
            ApplicationKind kind,
            string? publisher,
            string? version,
            string cleanupPossibility,
            string recommendedMethod,
            string? suggestedCommand = null,
            string? virtualDiskGuidance = null)
        {
            if (!buckets.TryGetValue(name, out var b))
            {
                b = new ProfileBuilder(name, kind, publisher, version, cleanupPossibility, recommendedMethod, suggestedCommand, virtualDiskGuidance);
                buckets[name] = b;
            }
            return b;
        }

        // Phase 1: Specialized Dev Environments, AI Runtimes & Browsers (always prioritized).
        foreach (var entry in candidates)
        {
            var path = PathUtil.Normalize(entry.FullPath);
            if (string.IsNullOrEmpty(path) || entry.AllocatedSize <= 0)
            {
                continue;
            }

            if (TryMatchSpecialized(entry, path, buildOutputSiblings, GetOrCreate, out var matchedPath))
            {
                claimedPaths.Add(matchedPath);
            }
        }

        // Phase 2: Registry-registered Installed Applications (via InstallLocation).
        var installLocationMatches = installedApps
            .Where(a => !string.IsNullOrWhiteSpace(a.InstallLocation))
            .Select(a => (App: a, NormLoc: PathUtil.Normalize(a.InstallLocation!)))
            .Where(x => x.NormLoc.Length > 3 && !x.NormLoc.EndsWith(@"\Windows", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.NormLoc.Length)
            .ToList();

        foreach (var entry in candidates.Where(e => e.IsDirectory && e.AllocatedSize >= 10L * 1024 * 1024))
        {
            var path = PathUtil.Normalize(entry.FullPath);
            if (IsUnderAny(path, claimedPaths))
            {
                continue;
            }

            var match = installLocationMatches.FirstOrDefault(x =>
                path.Equals(x.NormLoc, StringComparison.OrdinalIgnoreCase));
            if (match.App is not null)
            {
                var builder = GetOrCreate(
                    match.App.DisplayName.Trim(),
                    ApplicationKind.InstalledApp,
                    match.App.Publisher,
                    match.App.DisplayVersion,
                    "Uninstall via Windows Settings (do not delete manually)",
                    "Uninstall unused applications from Windows Settings → Apps → Installed apps so registry keys and services are removed cleanly.");
                builder.AddLocation(entry, "Install Folder", isVirtualDisk: false);
                claimedPaths.Add(path);
            }
        }

        // Phase 3: Significant unclaimed folders (>= 50 MB) directly under standard app locations.
        var dirByPath = new Dictionary<string, EntryView>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in candidates.Where(c => c.IsDirectory && c.AllocatedSize >= MinDiscoveredFolderBytes))
        {
            var norm = PathUtil.Normalize(e.FullPath);
            dirByPath.TryAdd(norm, e);
        }

        foreach (var (path, entry) in dirByPath.OrderByDescending(kvp => kvp.Value.AllocatedSize))
        {
            if (OverlapsAny(path, claimedPaths))
            {
                continue;
            }

            if (!TryGetStandardAppRootChild(path, out var rootRole, out var appFolderName))
            {
                continue;
            }

            if (GenericRootNoise.Contains(appFolderName))
            {
                continue;
            }

            // Skip Microsoft\ subfolder noise handled elsewhere unless it's a real big app
            if (appFolderName.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var reg = FindBestRegistration(appFolderName, installedApps);
            var displayName = reg?.DisplayName ?? CleanFolderDisplayName(appFolderName);
            var builder = GetOrCreate(
                displayName,
                ApplicationKind.InstalledApp,
                reg?.Publisher,
                reg?.DisplayVersion,
                "Review before deleting (app data / binaries)",
                "Do not assume deleting an application's data directory is safe. Uninstall unused apps via Windows Settings or clear caches from inside the app.");
            builder.AddLocation(entry, rootRole, isVirtualDisk: false);
            claimedPaths.Add(path);
        }

        return buckets.Values
            .Select(b => b.Build())
            .Where(p => p.TotalAllocatedBytes > 0 && p.Locations.Count > 0)
            .OrderByDescending(p => p.TotalAllocatedBytes)
            .ToList();
    }

    private static bool TryMatchSpecialized(
        EntryView entry,
        string path,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? siblings,
        Func<string, ApplicationKind, string?, string?, string, string, string?, string?, ProfileBuilder> getOrCreate,
        out string matchedPath)
    {
        matchedPath = path;
        var name = entry.Name;
        var ext = entry.Extension ?? PathUtil.GetExtension(name);
        var isVhdx = !entry.IsDirectory &&
                     (ext.Equals("vhdx", StringComparison.OrdinalIgnoreCase) || ext.Equals("vhd", StringComparison.OrdinalIgnoreCase));

        // 1. Docker
        if ((entry.IsDirectory && (EndsWithPath(path, @"\AppData\Local\Docker") ||
                                   EndsWithPath(path, @"\ProgramData\Docker") ||
                                   EndsWithPath(path, @"\Program Files\Docker\Docker") ||
                                   EndsWithPath(path, @"\.docker"))) ||
            (isVhdx && path.Contains(@"\Docker\", StringComparison.OrdinalIgnoreCase)))
        {
            var b = getOrCreate(
                "Docker",
                ApplicationKind.DevEnvironment,
                "Docker Inc.",
                null,
                "Prune images/cache + compact VHDX (never delete VHDX manually)",
                "Run `docker system prune` inside Docker to remove unused images/containers/build cache. To actually reclaim host disk space, shut down WSL and compact the VHDX file.",
                "docker system prune -a && wsl --shutdown",
                "Deleting files or images inside Docker does NOT automatically shrink the host VHDX file. After pruning, run `wsl --shutdown` and compact the VHDX using elevated `Optimize-VHD -Mode Full` (Hyper-V) or `diskpart` (`compact vdisk`). Never delete or edit a VHDX manually.");
            b.AddLocation(entry, isVhdx ? "Virtual Disk (VHDX)" : "Container Data / Cache", isVhdx);
            return true;
        }

        // 2. WSL (Windows Subsystem for Linux)
        if ((entry.IsDirectory && (EndsWithPath(path, @"\AppData\Local\wsl") ||
                                   EndsWithPath(path, @"\Program Files\WSL") ||
                                   IsCanonicalWslPackage(path))) ||
            (isVhdx && (path.Contains(@"\AppData\Local\wsl\", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains(@"CanonicalGroupLimited.", StringComparison.OrdinalIgnoreCase))))
        {
            var b = getOrCreate(
                "WSL (Linux Distributions)",
                ApplicationKind.DevEnvironment,
                "Microsoft",
                null,
                "Clean inside distro + compact VHDX (never delete VHDX manually)",
                "Remove unneeded packages/files inside your Linux distro, run `wsl --shutdown`, then compact its `ext4.vhdx` using supported Windows tools.",
                "wsl --shutdown",
                "Deleting files inside a WSL Linux distribution does NOT automatically shrink the host `ext4.vhdx` image. Shut down WSL completely before running `Optimize-VHD -Mode Full` or `diskpart compact vdisk`. Never manually delete or modify `.vhdx` files.");
            b.AddLocation(entry, isVhdx ? "Distro Virtual Disk (VHDX)" : path.Contains("Program Files") ? "WSL Runtime" : "WSL Distribution Storage", isVhdx);
            return true;
        }

        // 3. Visual Studio
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\ProgramData\Microsoft\VisualStudio\Packages") ||
             EndsWithPath(path, @"\Program Files\Microsoft Visual Studio") ||
             EndsWithPath(path, @"\AppData\Local\Microsoft\VisualStudio")))
        {
            var role = path.Contains(@"\Packages", StringComparison.OrdinalIgnoreCase)
                ? "Component / Download Cache"
                : path.Contains(@"\Program Files\", StringComparison.OrdinalIgnoreCase)
                    ? "IDE Installation"
                    : "User Data & Cache";
            var b = getOrCreate(
                "Visual Studio",
                ApplicationKind.DevEnvironment,
                "Microsoft",
                null,
                "Manage workloads & cache via Visual Studio Installer",
                "Never manually delete `ProgramData\\Microsoft\\VisualStudio\\Packages` as it breaks repairs and updates. Use Visual Studio Installer to remove unused workloads.",
                null,
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 4. Android Studio & SDK
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\AppData\Local\Android\Sdk") ||
             EndsWithPath(path, @"\.android") ||
             EndsWithPath(path, @"\.gradle\caches") ||
             EndsWithPath(path, @"\.gradle\wrapper\dists") ||
             EndsWithPath(path, @"\Program Files\Android\Android Studio")))
        {
            var role = path.Contains(@"\Sdk", StringComparison.OrdinalIgnoreCase) ? "Android SDK / Emulators"
                : path.Contains(@"\.android", StringComparison.OrdinalIgnoreCase) ? "AVD / Android Config"
                : path.Contains(@"\.gradle", StringComparison.OrdinalIgnoreCase) ? "Gradle Cache"
                : "IDE Installation";
            var b = getOrCreate(
                "Android Studio & SDK",
                ApplicationKind.DevEnvironment,
                "Google / JetBrains",
                null,
                "Remove old emulator images & prune Gradle cache",
                "Delete unused AVD emulators and SDK platforms via Android Studio SDK Manager. Gradle caches can be cleared and will re-download on build.",
                "sdkmanager --list_installed",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 5. Ollama & Local AI Models
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\.ollama\models") ||
             EndsWithPath(path, @"\AppData\Local\Programs\Ollama") ||
             EndsWithPath(path, @"\.cache\huggingface") ||
             EndsWithPath(path, @"\.cache\torch") ||
             EndsWithPath(path, @"\.cache\whisper")))
        {
            var role = path.Contains("huggingface", StringComparison.OrdinalIgnoreCase) ? "Hugging Face Model Cache"
                : path.Contains("torch", StringComparison.OrdinalIgnoreCase) ? "PyTorch Model Cache"
                : path.Contains("whisper", StringComparison.OrdinalIgnoreCase) ? "Whisper Model Cache"
                : path.Contains("models", StringComparison.OrdinalIgnoreCase) ? "Downloaded LLM Models"
                : "Ollama Runtime";
            var b = getOrCreate(
                "Ollama & Local AI Models",
                ApplicationKind.AiAndRuntime,
                "Ollama / Hugging Face",
                null,
                "Remove unused model weights via CLI",
                "Use `ollama list` and `ollama rm <model>` to remove unused multi-GB model blobs cleanly rather than deleting random blob files.",
                "ollama list",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 6. Node.js & Web Tooling
        if (entry.IsDirectory &&
            !ContainsPathSegmentSequence(path, @"\AppData\Roaming\npm\node_modules") &&
            !ContainsPathSegmentSequence(path, @"\.vscode\extensions") &&
            !ContainsPathSegmentSequence(path, @"\.cursor\extensions") &&
            !ContainsPathSegmentSequence(path, @"\AppData\Local\Programs") &&
            (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("npm-cache", StringComparison.OrdinalIgnoreCase) ||
             name.Equals(".npm", StringComparison.OrdinalIgnoreCase) ||
             name.Equals(".pnpm-store", StringComparison.OrdinalIgnoreCase) ||
             EndsWithPath(path, @"\pnpm\store") ||
             EndsWithPath(path, @"\Yarn\Cache") ||
             EndsWithPath(path, @"\.yarn\cache") ||
             EndsWithPath(path, @"\.bun\install\cache") ||
             EndsWithPath(path, @"\AppData\Local\ms-playwright") ||
             EndsWithPath(path, @"\AppData\Local\Cypress\Cache") ||
             EndsWithPath(path, @"\AppData\Local\electron\Cache") ||
             EndsWithPath(path, @"\AppData\Local\electron-builder\Cache") ||
             WebBuildDirNames.Contains(name)))
        {
            var role = name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ? "Project Dependencies"
                : WebBuildDirNames.Contains(name) ? "Framework Build Cache"
                : "Package Download Cache";
            var b = getOrCreate(
                "Node.js & Web Projects",
                ApplicationKind.DevEnvironment,
                "OpenJS / npm / pnpm",
                null,
                "Safe to clear caches; reinstall old node_modules on demand",
                "Clear package download caches with `npm cache clean --force` / `pnpm store prune`. Inactive `node_modules` and `.next`/`.vite` build folders can be restored anytime via `npm install` / `npm run build`.",
                "npm cache clean --force",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 7. .NET & NuGet
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\.nuget\packages") ||
             EndsWithPath(path, @"\NuGet\http-cache") ||
             EndsWithPath(path, @"\NuGet\v3-cache") ||
             IsPairedDotNetBuildFolder(entry, path, siblings)))
        {
            var role = path.Contains("nuget", StringComparison.OrdinalIgnoreCase) ? "NuGet Package Cache" : "Build Output (bin/obj)";
            var b = getOrCreate(
                ".NET & NuGet",
                ApplicationKind.DevEnvironment,
                "Microsoft",
                null,
                "Clear NuGet cache or clean stale bin/obj outputs",
                "Use `dotnet nuget locals all --clear` to reclaim NuGet cache space (re-downloaded on `dotnet restore`). Paired `bin`/`obj` folders regenerate with `dotnet build`.",
                "dotnet nuget locals all --clear",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8. Python
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\pip\cache") ||
             EndsWithPath(path, @"\uv\cache") ||
             EndsWithPath(path, @"\conda\pkgs") ||
             EndsWithPath(path, @"\.conda\pkgs") ||
             ((name.Equals(".venv", StringComparison.OrdinalIgnoreCase) || name.Equals("venv", StringComparison.OrdinalIgnoreCase)) && !path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase))))
        {
            var role = name.Equals(".venv", StringComparison.OrdinalIgnoreCase) || name.Equals("venv", StringComparison.OrdinalIgnoreCase)
                ? "Virtual Environment"
                : "Package Download Cache";
            var b = getOrCreate(
                "Python",
                ApplicationKind.DevEnvironment,
                "Python Software Foundation",
                null,
                "Clear pip/uv caches; recreate inactive venvs",
                "Clear download caches via `pip cache purge` or `uv cache clean`. Inactive `.venv` folders can be recreated from `requirements.txt` or `pyproject.toml`.",
                "pip cache purge",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8b. Rust & Cargo
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\.cargo\registry\cache") ||
             EndsWithPath(path, @"\.cargo\registry\src") ||
             EndsWithPath(path, @"\.cargo\git\checkouts") ||
             EndsWithPath(path, @"\.cargo\git\db") ||
             EndsWithPath(path, @"\.rustup\toolchains") ||
             (name.Equals("target", StringComparison.OrdinalIgnoreCase) && !path.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) && !path.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase))))
        {
            var role = name.Equals("target", StringComparison.OrdinalIgnoreCase) ? "Build Output (target)"
                : path.Contains(".rustup", StringComparison.OrdinalIgnoreCase) ? "Rust Toolchains"
                : "Cargo Registry / Git Cache";
            var b = getOrCreate(
                "Rust & Cargo",
                ApplicationKind.DevEnvironment,
                "Rust Foundation",
                null,
                "Clear Cargo caches or run `cargo clean` on stale targets",
                "Cargo registry/git caches re-download automatically on `cargo build`. Stale project `target` folders can be cleaned with `cargo clean`.",
                "cargo clean",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8c. Go (Golang)
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\AppData\Local\go-build") ||
             EndsWithPath(path, @"\go\pkg\mod\cache") ||
             EndsWithPath(path, @"\go\pkg\mod")))
        {
            var role = path.Contains("go-build", StringComparison.OrdinalIgnoreCase) ? "Go Build Cache" : "Go Module Cache";
            var b = getOrCreate(
                "Go (Golang)",
                ApplicationKind.DevEnvironment,
                "Google / Go Team",
                null,
                "Clear Go build & module caches",
                "Use `go clean -cache` and `go clean -modcache` to safely remove cached build artifacts and downloaded Go modules.",
                "go clean -cache -modcache",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8d. Java / JVM (Maven, Ivy, SBT)
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\.m2\repository") ||
             EndsWithPath(path, @"\.ivy2\cache") ||
             EndsWithPath(path, @"\.sbt")))
        {
            var role = path.Contains(".m2", StringComparison.OrdinalIgnoreCase) ? "Maven Local Repository"
                : path.Contains(".ivy2", StringComparison.OrdinalIgnoreCase) ? "Ivy Cache"
                : "SBT Cache";
            var b = getOrCreate(
                "Java / JVM (Maven & SBT)",
                ApplicationKind.DevEnvironment,
                "Apache / Lightbend",
                null,
                "Safe to clear dependency caches",
                "Local Maven/Ivy/SBT dependency caches are automatically re-downloaded on the next build.",
                "mvn dependency:purge-local-repository",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8e. Flutter & Dart
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\AppData\Local\Pub\Cache") ||
             EndsWithPath(path, @"\.pub-cache") ||
             name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase)))
        {
            var role = name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase) ? "Project Tool Cache" : "Pub Package Cache";
            var b = getOrCreate(
                "Flutter & Dart",
                ApplicationKind.DevEnvironment,
                "Google",
                null,
                "Clear Pub cache or run `flutter clean`",
                "Pub package caches and `.dart_tool` folders regenerate automatically via `flutter pub get`.",
                "flutter clean && flutter pub get",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8f. C / C++ (vcpkg, Conan, CMake)
        if (entry.IsDirectory &&
            (EndsWithPath(path, @"\AppData\Local\vcpkg\archives") ||
             EndsWithPath(path, @"\.conan2\p") ||
             EndsWithPath(path, @"\.conan\data") ||
             name.Equals("cmake-build-debug", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("cmake-build-release", StringComparison.OrdinalIgnoreCase)))
        {
            var role = path.Contains("vcpkg", StringComparison.OrdinalIgnoreCase) ? "vcpkg Binary Archives"
                : path.Contains("conan", StringComparison.OrdinalIgnoreCase) ? "Conan Package Cache"
                : "CMake Build Output";
            var b = getOrCreate(
                "C / C++ (vcpkg, Conan & CMake)",
                ApplicationKind.DevEnvironment,
                "C++ Ecosystem",
                null,
                "Clean vcpkg/Conan caches and stale CMake builds",
                "vcpkg binary archives, Conan caches, and CMake build folders are rebuildable from source.",
                "conan remove \"*\" -c",
                null);
            b.AddLocation(entry, role, false);
            return true;
        }

        // 8g. PHP & Composer
        if (entry.IsDirectory && EndsWithPath(path, @"\AppData\Local\Composer"))
        {
            var b = getOrCreate(
                "PHP & Composer",
                ApplicationKind.DevEnvironment,
                "Composer",
                null,
                "Clear Composer package cache",
                "Run `composer clear-cache` to remove downloaded PHP package archives.",
                "composer clear-cache",
                null);
            b.AddLocation(entry, "Composer Download Cache", false);
            return true;
        }

        // 9. Browsers
        if (entry.IsDirectory)
        {
            string? browserName =
                EndsWithPath(path, @"\Google\Chrome") ? "Google Chrome"
                : EndsWithPath(path, @"\Microsoft\Edge") ? "Microsoft Edge"
                : EndsWithPath(path, @"\BraveSoftware\Brave-Browser") ? "Brave Browser"
                : EndsWithPath(path, @"\Mozilla\Firefox") ? "Mozilla Firefox"
                : null;
            if (browserName is not null)
            {
                var role = path.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase) ? "Browser Installation" : "Profile & Cache Data";
                var b = getOrCreate(
                    browserName,
                    ApplicationKind.Browser,
                    browserName == "Microsoft Edge" ? "Microsoft" : browserName == "Google Chrome" ? "Google" : browserName == "Brave Browser" ? "Brave Software" : "Mozilla",
                    null,
                    "Clear browser cache from inside browser settings",
                    "Use the browser's built-in Clear Browsing Data dialog for caches rather than deleting profile folders directly (which would lose bookmarks, logins, and extensions).",
                    null,
                    null);
                b.AddLocation(entry, role, false);
                return true;
            }
        }

        return false;
    }

    private static bool IsPairedDotNetBuildFolder(
        EntryView entry,
        string path,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? siblings)
    {
        if (!entry.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
            !entry.Name.Equals("obj", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\ProgramData\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\Android\Sdk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!entry.ParentEntryId.HasValue || siblings is null)
        {
            return false;
        }

        var pid = entry.ParentEntryId.Value;
        return siblings.Contains((pid, "bin")) && siblings.Contains((pid, "obj"));
    }

    private static bool TryGetStandardAppRootChild(string normalizedPath, out string role, out string folderName)
    {
        role = string.Empty;
        folderName = string.Empty;

        (string Marker, string Role)[] roots =
        [
            (@"\Program Files\", "Program Files"),
            (@"\Program Files (x86)\", "Program Files (x86)"),
            (@"\ProgramData\", "ProgramData"),
            (@"\AppData\Local\Programs\", "Per-User Install"),
            (@"\AppData\Local\Packages\", "Store / MSIX Package"),
            (@"\AppData\Local\", "AppData (Local)"),
            (@"\AppData\Roaming\", "AppData (Roaming)")
        ];

        foreach (var (marker, label) in roots)
        {
            var idx = normalizedPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var rest = normalizedPath[(idx + marker.Length)..];
            if (rest.Length == 0 || rest.Contains('\\')) continue;
            role = label;
            folderName = rest;
            return true;
        }

        return false;
    }

    private static InstalledAppRegistration? FindBestRegistration(
        string folderName,
        IReadOnlyList<InstalledAppRegistration> installedApps)
    {
        var normFolder = folderName.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();
        if (normFolder.Length < 4) return null;

        return installedApps.FirstOrDefault(a =>
        {
            var normName = a.DisplayName.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();
            return normName.Equals(normFolder, StringComparison.OrdinalIgnoreCase) ||
                   normName.StartsWith(normFolder, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string CleanFolderDisplayName(string folderName)
    {
        // Shorten Store package names like "CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc" -> "Ubuntu"
        var underscore = folderName.IndexOf('_');
        if (underscore > 4 && folderName.Length - underscore > 8)
        {
            return folderName[..underscore];
        }

        return folderName;
    }

    private static bool IsCanonicalWslPackage(string path) =>
        path.Contains(@"\AppData\Local\Packages\CanonicalGroupLimited.", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOf('\\', path.IndexOf("CanonicalGroupLimited.", StringComparison.OrdinalIgnoreCase)) < 0;

    private static bool IsUnderAny(string path, List<string> claimedPaths)
    {
        for (var i = 0; i < claimedPaths.Count; i++)
        {
            var c = claimedPaths[i];
            if (path.Equals(c, StringComparison.OrdinalIgnoreCase)) return true;
            var prefix = c.EndsWith('\\') ? c : c + "\\";
            if (path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool OverlapsAny(string path, List<string> claimedPaths)
    {
        var pPrefix = path.EndsWith('\\') ? path : path + "\\";
        for (var i = 0; i < claimedPaths.Count; i++)
        {
            var c = claimedPaths[i];
            if (path.Equals(c, StringComparison.OrdinalIgnoreCase)) return true;
            var cPrefix = c.EndsWith('\\') ? c : c + "\\";
            if (path.StartsWith(cPrefix, StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith(pPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool EndsWithPath(string path, string suffix) =>
        path.Length >= suffix.Length && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPathSegmentSequence(string path, string seq) =>
        path.Contains(seq, StringComparison.OrdinalIgnoreCase);

    private sealed class ProfileBuilder(
        string name,
        ApplicationKind kind,
        string? publisher,
        string? version,
        string cleanupPossibility,
        string recommendedMethod,
        string? suggestedCommand,
        string? virtualDiskGuidance)
    {
        private readonly List<ApplicationStorageLocation> _rawLocations = new();
        private bool _hasVirtualDisk;

        public void AddLocation(EntryView entry, string role, bool isVirtualDisk)
        {
            if (isVirtualDisk) _hasVirtualDisk = true;
            _rawLocations.Add(new ApplicationStorageLocation(
                entry.EntryId,
                PathUtil.Normalize(entry.FullPath),
                role,
                entry.AllocatedSize,
                entry.LogicalSize,
                entry.IsDirectory ? entry.FileCount : 1,
                entry.ModifiedUtc,
                isVirtualDisk,
                entry.IsDirectory));
        }

        public ApplicationStorageProfile Build()
        {
            // Deduplicate nested locations: prefer explicit VHDX files over their parent folder
            // when inside Docker/WSL so the user sees exact virtual disk paths.
            var ordered = _rawLocations
                .OrderByDescending(l => l.IsVirtualDisk)
                .ThenBy(l => l.FullPath.Length)
                .ToList();

            var kept = new List<ApplicationStorageLocation>(ordered.Count);
            foreach (var loc in ordered)
            {
                var overlaps = kept.Any(k =>
                {
                    if (k.FullPath.Equals(loc.FullPath, StringComparison.OrdinalIgnoreCase)) return true;
                    // Drop ancestor if a VHDX inside it was already kept; drop descendant if ancestor was already kept.
                    var kPrefix = k.FullPath.EndsWith('\\') ? k.FullPath : k.FullPath + "\\";
                    var lPrefix = loc.FullPath.EndsWith('\\') ? loc.FullPath : loc.FullPath + "\\";
                    return loc.FullPath.StartsWith(kPrefix, StringComparison.OrdinalIgnoreCase) ||
                           (k.IsVirtualDisk && k.FullPath.StartsWith(lPrefix, StringComparison.OrdinalIgnoreCase));
                });

                if (!overlaps)
                {
                    kept.Add(loc);
                }
            }

            kept.Sort((a, b) => b.AllocatedBytes.CompareTo(a.AllocatedBytes));

            var totalAlloc = kept.Sum(l => l.AllocatedBytes);
            var totalLogical = kept.Sum(l => l.LogicalBytes);
            var totalFiles = kept.Sum(l => l.FileCount);
            var lastMod = kept.Where(l => l.ModifiedUtc.HasValue).Select(l => l.ModifiedUtc).Max();

            return new ApplicationStorageProfile(
                name, kind, publisher, version,
                totalAlloc, totalLogical, totalFiles, lastMod,
                _hasVirtualDisk, cleanupPossibility, recommendedMethod,
                suggestedCommand, virtualDiskGuidance, kept);
        }
    }
}
