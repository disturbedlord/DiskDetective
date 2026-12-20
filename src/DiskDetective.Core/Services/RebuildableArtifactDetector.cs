using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;

namespace DiskDetective.Core.Services;

/// <summary>
/// Context-aware detector for re-downloadable caches, reinstallable project dependencies,
/// rebuildable outputs, Docker/WSL2 virtual disks (compact-only), and disposable temp folders.
/// Flags build/dependency folders unused for &gt;= 90 days as stale cleanup recommendations
/// and suggests concrete CLI rebuild/redownload commands wherever applicable.
/// </summary>
public static class RebuildableArtifactDetector
{
    public const int StaleBuildDaysThreshold = 90;

    private static readonly string[] NodePackageCacheNames =
    [
        "npm-cache",
        ".npm",
        ".pnpm-store"
    ];

    private static readonly string[] NodePackageCachePaths =
    [
        @"\pnpm\store",
        @"\Yarn\Cache",
        @"\.yarn\cache",
        @"\.bun\install\cache"
    ];

    private static readonly HashSet<string> WebBuildDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".next",
        ".nuxt",
        ".svelte-kit",
        ".astro",
        ".vite",
        ".parcel-cache",
        ".turbo",
        ".angular",
        ".expo"
    };

    private static readonly HashSet<string> PythonVenvNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".venv",
        "venv"
    };

    private static readonly HashSet<string> PythonCacheNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "__pycache__",
        ".pytest_cache",
        ".mypy_cache",
        ".ruff_cache"
    };

    public static RebuildableArtifactMatch? Evaluate(
        EntryView entry,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? buildOutputSiblings = null,
        DateTime? referenceUtc = null)
    {
        if (entry.AllocatedSize <= 0 && entry.LogicalSize <= 0)
        {
            return null;
        }

        var path = PathUtil.Normalize(entry.FullPath);
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var nowUtc = (referenceUtc ?? DateTime.UtcNow).ToUniversalTime();
        var match = MatchRule(entry, path, buildOutputSiblings);
        if (match is null)
        {
            return null;
        }

        int? daysSinceModified = null;
        if (entry.ModifiedUtc.HasValue)
        {
            var modUtc = entry.ModifiedUtc.Value.Kind == DateTimeKind.Utc
                ? entry.ModifiedUtc.Value
                : entry.ModifiedUtc.Value.ToUniversalTime();
            daysSinceModified = Math.Max(0, (int)(nowUtc - modUtc).TotalDays);
        }

        var isBuildOrDeps = match.Origin is ArtifactOrigin.RebuildableOutput or ArtifactOrigin.ReinstallableDependencies;
        var isStale = isBuildOrDeps && daysSinceModified.HasValue && daysSinceModified.Value >= StaleBuildDaysThreshold;

        return match with
        {
            IsStaleBuild = isStale,
            DaysSinceModified = daysSinceModified
        };
    }

    private static RebuildableArtifactMatch? MatchRule(
        EntryView entry,
        string path,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? buildOutputSiblings)
    {
        var name = entry.Name;
        var isInsideWindows = ContainsRootPrefix(path, @"\Windows\");
        var isInsideProgramFiles = ContainsPathSegment(path, "Program Files") || ContainsPathSegment(path, "Program Files (x86)");

        // 1. Files: Only detect Docker / WSL2 virtual disks outside Program Files / Windows.
        if (!entry.IsDirectory)
        {
            var ext = entry.Extension ?? PathUtil.GetExtension(name);
            if ((ext.Equals("vhdx", StringComparison.OrdinalIgnoreCase) || ext.Equals("vhd", StringComparison.OrdinalIgnoreCase)) &&
                !isInsideProgramFiles && !isInsideWindows &&
                IsDockerWslLocation(path))
            {
                return new RebuildableArtifactMatch(
                    entry,
                    ArtifactOrigin.ContainerVirtualDisk,
                    "Docker / WSL2",
                    "VIRTUAL DISK · COMPACT ONLY",
                    "WSL2/Docker virtual disk. Never delete VHDX manually; prune inside container/WSL then compact via Optimize-VHD or diskpart compact vdisk.",
                    RequiresSpecialTool: true,
                    SuggestedCommand: "wsl --shutdown");
            }

            return null;
        }

        // 2. Hard safety guards for Windows / Program Files directories.
        if (isInsideWindows)
        {
            if (EndsWithPath(path, @"\Windows\Temp") || EndsWithPath(path, @"\Windows\Minidump"))
            {
                return new RebuildableArtifactMatch(
                    entry,
                    ArtifactOrigin.DisposableTemp,
                    "System / Temp",
                    "TEMP / CRASH DUMPS",
                    "Temporary files or crash dumps (files in use by active apps must be skipped).",
                    RequiresSpecialTool: false);
            }

            return null;
        }

        if (isInsideProgramFiles)
        {
            return null;
        }

        // 3. Disposable OS / User Temp & Crash Dumps
        if (ContainsPathSegmentSequence(path, @"\AppData\Local\Temp", exactEnd: true) ||
            ContainsPathSegmentSequence(path, @"\AppData\Local\CrashDumps", exactEnd: true))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.DisposableTemp,
                "System / Temp",
                "TEMP / CRASH DUMPS",
                "Temporary files or crash dumps (files in use by active apps must be skipped).",
                RequiresSpecialTool: false);
        }

        // 4. Docker & WSL2 directories
        if (ContainsPathSegmentSequence(path, @"\AppData\Local\Docker\wsl", exactEnd: true) ||
            ContainsPathSegmentSequence(path, @"\AppData\Local\wsl", exactEnd: true) ||
            ContainsPathSegmentSequence(path, @"\ProgramData\Docker", exactEnd: true))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.ContainerVirtualDisk,
                "Docker / WSL2",
                "VIRTUAL DISK · COMPACT ONLY",
                "WSL2/Docker virtual disk. Never delete VHDX manually; prune inside container/WSL then compact via Optimize-VHD or diskpart compact vdisk.",
                RequiresSpecialTool: true,
                SuggestedCommand: "wsl --shutdown");
        }

        // 5. Visual Studio Installer payload cache
        if (ContainsPathSegmentSequence(path, @"\ProgramData\Microsoft\VisualStudio\Packages", exactEnd: true))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                ".NET / Visual Studio",
                "INSTALLER CACHE",
                "Visual Studio installer payload cache; manage or clear safely via Visual Studio Installer.",
                RequiresSpecialTool: true);
        }

        // 6. Node / React / Web
        if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
        {
            if (IsExcludedNodeModules(path))
            {
                return null;
            }

            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.ReinstallableDependencies,
                "Node / React",
                "REINSTALLABLE · npm/pnpm install",
                "Project dependencies; re-downloaded from package.json & lockfile (npm, pnpm, or yarn install).",
                RequiresSpecialTool: false,
                SuggestedCommand: "npm install");
        }

        if (NodePackageCacheNames.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase)) ||
            NodePackageCachePaths.Any(suffix => EndsWithPath(path, suffix)))
        {
            var cmd = name.Contains("pnpm", StringComparison.OrdinalIgnoreCase) || EndsWithPath(path, @"\pnpm\store")
                ? "pnpm store prune"
                : path.Contains("yarn", StringComparison.OrdinalIgnoreCase)
                    ? "yarn cache clean"
                    : path.Contains(@"\.bun\", StringComparison.OrdinalIgnoreCase)
                        ? "bun pm cache rm"
                        : "npm cache clean --force";

            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Node / React",
                "REDOWNLOADABLE CACHE",
                "Package manager download cache; re-downloaded automatically on install.",
                RequiresSpecialTool: false,
                SuggestedCommand: cmd);
        }

        if (WebBuildDirNames.Contains(name))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RebuildableOutput,
                "Node / React",
                "REBUILDABLE BUILD",
                "Framework build output/cache; regenerated on next dev/build run.",
                RequiresSpecialTool: false,
                SuggestedCommand: "npm run build");
        }

        // 7. Python
        if (EndsWithPath(path, @"\pip\cache"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Python",
                "REDOWNLOADABLE CACHE",
                "pip package download cache; re-downloaded automatically on pip install.",
                RequiresSpecialTool: false,
                SuggestedCommand: "pip cache purge");
        }

        if (EndsWithPath(path, @"\uv\cache"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Python",
                "REDOWNLOADABLE CACHE",
                "uv package download cache; re-downloaded automatically on uv sync/install.",
                RequiresSpecialTool: false,
                SuggestedCommand: "uv cache clean");
        }

        if (EndsWithPath(path, @"\conda\pkgs"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Python",
                "REDOWNLOADABLE CACHE",
                "Conda package download cache; safe to prune unused tarballs and packages.",
                RequiresSpecialTool: false,
                SuggestedCommand: "conda clean --packages --tarballs");
        }

        if (PythonCacheNames.Contains(name))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RebuildableOutput,
                "Python",
                "REBUILDABLE CACHE",
                "Python bytecode or tool cache; regenerated automatically on next run.",
                RequiresSpecialTool: false);
        }

        if (PythonVenvNames.Contains(name) && !ContainsPathSegment(path, "AppData"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RebuildableOutput,
                "Python",
                "REBUILDABLE VENV",
                "Python virtual environment; recreate from pyproject.toml or requirements.txt.",
                RequiresSpecialTool: false,
                SuggestedCommand: "python -m venv .venv && pip install -r requirements.txt");
        }

        // 8. .NET / NuGet
        if (EndsWithPath(path, @"\.nuget\packages") ||
            EndsWithPath(path, @"\NuGet\v3-cache") ||
            EndsWithPath(path, @"\NuGet\http-cache") ||
            name.Equals(".nuget", StringComparison.OrdinalIgnoreCase))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                ".NET / Visual Studio",
                "REDOWNLOADABLE CACHE",
                "NuGet package cache; re-downloaded automatically on dotnet restore.",
                RequiresSpecialTool: false,
                SuggestedCommand: "dotnet nuget locals all --clear");
        }

        if ((name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) &&
            !ContainsPathSegment(path, "AppData") &&
            !ContainsPathSegment(path, "ProgramData") &&
            !ContainsPathSegment(path, ".local") &&
            !ContainsPathSegmentSequence(path, @"\Android\Sdk", exactEnd: false) &&
            entry.ParentEntryId.HasValue &&
            buildOutputSiblings is not null)
        {
            var pid = entry.ParentEntryId.Value;
            if (buildOutputSiblings.Contains((pid, "bin")) && buildOutputSiblings.Contains((pid, "obj")))
            {
                return new RebuildableArtifactMatch(
                    entry,
                    ArtifactOrigin.RebuildableOutput,
                    ".NET / Visual Studio",
                    "REBUILDABLE · dotnet build",
                    "Compiler build output; regenerated automatically by dotnet build.",
                    RequiresSpecialTool: false,
                    SuggestedCommand: "dotnet build");
            }
        }

        // 9. Java / Android / Flutter / Rust / Go
        if (EndsWithPath(path, @"\.gradle\caches") ||
            EndsWithPath(path, @"\.gradle\wrapper\dists") ||
            name.Equals(".gradle", StringComparison.OrdinalIgnoreCase))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Java / Android",
                "REDOWNLOADABLE CACHE",
                "Gradle dependency/wrapper cache; re-downloaded automatically on build.",
                RequiresSpecialTool: false,
                SuggestedCommand: "gradlew build");
        }

        if (EndsWithPath(path, @"\.m2\repository"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Java / Android",
                "REDOWNLOADABLE CACHE",
                "Maven local repository cache; re-downloaded automatically on build.",
                RequiresSpecialTool: false,
                SuggestedCommand: "mvn dependency:resolve");
        }

        if (EndsWithPath(path, @"\.cargo\registry") || EndsWithPath(path, @"\.cargo\git"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Rust / Go / Dart",
                "REDOWNLOADABLE CACHE",
                "Cargo package cache; re-downloaded automatically on cargo build.",
                RequiresSpecialTool: false,
                SuggestedCommand: "cargo build");
        }

        if (EndsWithPath(path, @"\go\pkg\mod"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Rust / Go / Dart",
                "REDOWNLOADABLE CACHE",
                "Go module cache; re-downloaded automatically on go build/mod download.",
                RequiresSpecialTool: false,
                SuggestedCommand: "go clean -modcache");
        }

        if (EndsWithPath(path, @"\Pub\Cache"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "Rust / Go / Dart",
                "REDOWNLOADABLE CACHE",
                "Dart/Flutter pub package cache; re-downloaded automatically on flutter pub get.",
                RequiresSpecialTool: false,
                SuggestedCommand: "flutter pub get");
        }

        if (name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RebuildableOutput,
                "Rust / Go / Dart",
                "REBUILDABLE CACHE",
                "Dart/Flutter tool cache; regenerated by flutter pub get.",
                RequiresSpecialTool: false,
                SuggestedCommand: "flutter pub get");
        }

        // 10. AI Models / Headless Test Browsers
        if (EndsWithPath(path, @"\.ollama\models"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "AI / Dev Browsers",
                "REDOWNLOADABLE WEIGHTS",
                "Downloaded Ollama models; inspect or remove via ollama list / ollama rm <model>.",
                RequiresSpecialTool: false,
                SuggestedCommand: "ollama list");
        }

        if (EndsWithPath(path, @"\.cache\huggingface"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "AI / Dev Browsers",
                "REDOWNLOADABLE WEIGHTS",
                "Hugging Face downloaded model cache; re-downloaded automatically when used.",
                RequiresSpecialTool: false);
        }

        if (name.Equals("ms-playwright", StringComparison.OrdinalIgnoreCase) ||
            EndsWithPath(path, @"\.cache\ms-playwright") ||
            EndsWithPath(path, @"\.cache\puppeteer"))
        {
            return new RebuildableArtifactMatch(
                entry,
                ArtifactOrigin.RedownloadableCache,
                "AI / Dev Browsers",
                "REDOWNLOADABLE BROWSERS",
                "Headless test browser binaries; re-downloadable via CLI.",
                RequiresSpecialTool: false,
                SuggestedCommand: "npx playwright install");
        }

        return null;
    }

    /// <summary>
    /// Detects all matching entries and deduplicates nested ancestor/descendant pairs.
    /// When a matched descendant accounts for &gt;= 70% of a matched ancestor's allocated size,
    /// the more specific descendant is kept. Otherwise the ancestor is kept and descendants dropped.
    /// Guarantee: no two returned items are ancestor/descendant of one another.
    /// </summary>
    public static IReadOnlyList<RebuildableArtifactMatch> DetectAndDeduplicate(
        IReadOnlyList<EntryView> candidates,
        IReadOnlySet<(long ParentEntryId, string LowerName)>? buildOutputSiblings = null,
        DateTime? referenceUtc = null)
    {
        var nowUtc = (referenceUtc ?? DateTime.UtcNow).ToUniversalTime();
        var raw = new List<RebuildableArtifactMatch>();
        foreach (var entry in candidates)
        {
            var match = Evaluate(entry, buildOutputSiblings, nowUtc);
            if (match is not null)
            {
                raw.Add(match);
            }
        }

        if (raw.Count <= 1)
        {
            return raw;
        }

        var byDepth = raw
            .OrderBy(m => PathUtil.Normalize(m.Entry.FullPath).Length)
            .ToList();

        var dropped = new bool[byDepth.Count];

        for (var i = 0; i < byDepth.Count; i++)
        {
            if (dropped[i])
            {
                continue;
            }

            var ancestorPath = PathUtil.Normalize(byDepth[i].Entry.FullPath);
            var ancestorSize = Math.Max(1L, byDepth[i].Entry.AllocatedSize);

            var hasDominantChild = false;
            for (var j = i + 1; j < byDepth.Count; j++)
            {
                if (dropped[j])
                {
                    continue;
                }

                var childPath = PathUtil.Normalize(byDepth[j].Entry.FullPath);
                if (PathUtil.IsSameOrUnder(childPath, ancestorPath) &&
                    !childPath.Equals(ancestorPath, StringComparison.OrdinalIgnoreCase))
                {
                    if ((double)byDepth[j].Entry.AllocatedSize / ancestorSize >= 0.70)
                    {
                        hasDominantChild = true;
                        break;
                    }
                }
            }

            if (hasDominantChild)
            {
                dropped[i] = true;
            }
            else
            {
                for (var j = i + 1; j < byDepth.Count; j++)
                {
                    if (dropped[j])
                    {
                        continue;
                    }

                    var childPath = PathUtil.Normalize(byDepth[j].Entry.FullPath);
                    if (PathUtil.IsSameOrUnder(childPath, ancestorPath) &&
                        !childPath.Equals(ancestorPath, StringComparison.OrdinalIgnoreCase))
                    {
                        dropped[j] = true;
                    }
                }
            }
        }

        var result = new List<RebuildableArtifactMatch>(byDepth.Count);
        for (var i = 0; i < byDepth.Count; i++)
        {
            if (!dropped[i])
            {
                result.Add(byDepth[i]);
            }
        }

        result.Sort((a, b) => b.Entry.AllocatedSize.CompareTo(a.Entry.AllocatedSize));
        return result;
    }

    private static bool IsDockerWslLocation(string normalizedPath) =>
        ContainsPathSegmentSequence(normalizedPath, @"\AppData\Local\Docker", exactEnd: false) ||
        ContainsPathSegmentSequence(normalizedPath, @"\AppData\Local\wsl", exactEnd: false) ||
        ContainsPathSegmentSequence(normalizedPath, @"\ProgramData\Docker", exactEnd: false) ||
        normalizedPath.Contains(@"\AppData\Local\Packages\CanonicalGroupLimited.", StringComparison.OrdinalIgnoreCase);

    private static bool IsExcludedNodeModules(string normalizedPath) =>
        ContainsPathSegmentSequence(normalizedPath, @"\AppData\Roaming\npm\node_modules", exactEnd: false) ||
        ContainsPathSegmentSequence(normalizedPath, @"\.vscode\extensions", exactEnd: false) ||
        ContainsPathSegmentSequence(normalizedPath, @"\.cursor\extensions", exactEnd: false) ||
        ContainsPathSegmentSequence(normalizedPath, @"\AppData\Local\Programs", exactEnd: false);

    private static bool ContainsRootPrefix(string path, string rootRelative)
    {
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
        {
            return false;
        }

        var segment = rootRelative.TrimEnd('\\');
        return path.Length >= 2 + segment.Length &&
               string.Compare(path, 2, segment, 0, segment.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
               (path.Length == 2 + segment.Length || path[2 + segment.Length] == '\\');
    }

    private static bool EndsWithPath(string path, string suffix) =>
        path.Length >= suffix.Length && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPathSegmentSequence(string path, string sequence, bool exactEnd)
    {
        if (exactEnd)
        {
            return path.EndsWith(sequence, StringComparison.OrdinalIgnoreCase);
        }

        var idx = path.IndexOf(sequence, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            var end = idx + sequence.Length;
            if (end == path.Length || path[end] == '\\')
            {
                return true;
            }

            idx = path.IndexOf(sequence, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool ContainsPathSegment(string path, string segment)
    {
        var needle = "\\" + segment;
        var idx = path.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            var end = idx + needle.Length;
            if (end == path.Length || path[end] == '\\')
            {
                return true;
            }

            idx = path.IndexOf(needle, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
