using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Core.Classification;

/// <summary>
/// Rule-based deletability intelligence engine (Module D).
/// Enforces safety invariants:
/// 1. Built-in Protected rules always execute first (priority 950–1000) and cannot be overridden.
/// 2. Filename, age, or size alone never classify an entry as SafeToDelete.
/// 3. Unknown entries default to read-only manual investigation.
/// </summary>
public sealed class ClassificationEngine
{
    public const int StaleBuildDaysThreshold = RebuildableArtifactDetector.StaleBuildDaysThreshold;

    private readonly IReadOnlyList<IClassificationRule> _builtInRules;
    private readonly IReadOnlyDictionary<string, IClassificationRule> _builtInById;

    public ClassificationEngine(IEnumerable<IClassificationRule>? extraRules = null)
    {
        var rules = BuildDefaultRules();
        if (extraRules is not null)
        {
            rules.AddRange(extraRules);
        }

        rules.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        _builtInRules = rules;
        _builtInById = rules.ToDictionary(r => r.RuleId, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ClassificationRuleDefinition> GetBuiltInRuleDefinitions() =>
        _builtInRules.Select(r => r.Definition).ToList();

    public static void ValidateCustomRule(ClassificationRuleDefinition rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            throw new ArgumentException("Rule name is required.", nameof(rule));
        }

        if (string.IsNullOrWhiteSpace(rule.Pattern))
        {
            throw new ArgumentException("Rule pattern is required.", nameof(rule));
        }

        if (!rule.AppliesToDirectories && !rule.AppliesToFiles)
        {
            throw new ArgumentException("Rule must apply to directories, files, or both.", nameof(rule));
        }

        if (rule.Category == DeletabilityCategory.SafeToDelete)
        {
            var hasConcreteScope = rule.PatternKind switch
            {
                ClassificationPatternKind.PathPrefix => rule.Pattern.Contains('\\') || rule.Pattern.Contains('/'),
                ClassificationPatternKind.PathContains => rule.Pattern.Contains('\\') || rule.Pattern.Contains('/'),
                ClassificationPatternKind.FileExtensionInFolder =>
                    !string.IsNullOrWhiteSpace(rule.RequiredParentPathContains) &&
                    (rule.RequiredParentPathContains.Contains('\\') || rule.RequiredParentPathContains.Contains('/')),
                ClassificationPatternKind.FolderNameExact =>
                    !string.IsNullOrWhiteSpace(rule.RequiredParentPathContains) &&
                    (rule.RequiredParentPathContains.Contains('\\') || rule.RequiredParentPathContains.Contains('/')),
                _ => false
            };

            if (!hasConcreteScope)
            {
                throw new ArgumentException(
                    "Rules targeting 'Safe to Delete' must specify a concrete folder or path scope (filename, extension, or age alone is not permitted).",
                    nameof(rule));
            }
        }
    }

    public ClassificationResult Classify(
        ClassificationContext context,
        IReadOnlyList<ClassificationRuleDefinition>? activeRules = null)
    {
        var enabledBuiltIns = new HashSet<string>(_builtInById.Keys, StringComparer.OrdinalIgnoreCase);
        var candidates = new List<IClassificationRule>(_builtInRules.Count + 8);

        if (activeRules is null)
        {
            candidates.AddRange(_builtInRules);
        }
        else
        {
            var stateById = activeRules.ToDictionary(r => r.RuleId, StringComparer.OrdinalIgnoreCase);
            foreach (var builtIn in _builtInRules)
            {
                // Core Protected rules can never be disabled in a way that exposes Windows/system files.
                var isProtectedGuard = builtIn.Definition.Category == DeletabilityCategory.Protected;
                if (!isProtectedGuard && stateById.TryGetValue(builtIn.RuleId, out var stored) && !stored.IsEnabled)
                {
                    enabledBuiltIns.Remove(builtIn.RuleId);
                    continue;
                }

                candidates.Add(builtIn);
            }

            foreach (var custom in activeRules.Where(r => !r.IsBuiltIn && r.IsEnabled))
            {
                // Custom rules are always clamped below built-in Protected guards (max priority 899).
                var effective = custom.Priority >= 900 ? custom with { Priority = 899 } : custom;
                candidates.Add(new CustomPatternRule(effective));
            }

            candidates.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        foreach (var rule in candidates)
        {
            var match = rule.Evaluate(context);
            if (match is not null)
            {
                return match;
            }
        }

        return BuildUnknownResult(context);
    }

    /// <summary>
    /// Deduplicates nested classified items (shortest path first) so aggregate recoverable totals
    /// never double-count children under an already-classified ancestor.
    /// </summary>
    public static IReadOnlyList<ClassifiedItemView> DeduplicateNestedMatches(IReadOnlyList<ClassifiedItemView> items)
    {
        if (items.Count <= 1)
        {
            return items;
        }

        var ordered = items
            .OrderBy(i => PathUtil.Normalize(i.FullPath).Length)
            .ThenByDescending(i => i.AllocatedSize)
            .ToList();

        var kept = new List<ClassifiedItemView>(ordered.Count);
        var keptPaths = new List<string>(ordered.Count);

        foreach (var item in ordered)
        {
            var path = PathUtil.Normalize(item.FullPath);
            var isCovered = false;

            for (var i = 0; i < keptPaths.Count; i++)
            {
                if (IsStrictDescendant(path, keptPaths[i]))
                {
                    isCovered = true;
                    break;
                }
            }

            if (!isCovered)
            {
                kept.Add(item);
                keptPaths.Add(path);
            }
        }

        kept.Sort((a, b) => b.AllocatedSize.CompareTo(a.AllocatedSize));
        return kept;
    }

    public static ConfidenceLevel ToConfidenceLevel(double confidence) => confidence switch
    {
        >= 0.85 => ConfidenceLevel.High,
        >= 0.55 => ConfidenceLevel.Medium,
        _ => ConfidenceLevel.Low
    };

    private static ClassificationResult BuildUnknownResult(ClassificationContext context)
    {
        var days = ComputeDaysSinceModified(context.Entry.ModifiedUtc, context.ReferenceUtc);
        return new ClassificationResult(
            DeletabilityCategory.Unknown,
            0.20,
            ConfidenceLevel.Low,
            "builtin.unknown.default",
            "Unclassified / Unknown",
            "Purpose could not be confidently established by any built-in or custom rule.",
            "Deleting unknown files may break applications or cause permanent loss of personal data.",
            "Inspect contents manually before taking any action.",
            SuggestedCommand: null,
            CanDeleteDirectly: false,
            IsStaleBuild: false,
            DaysSinceModified: days);
    }

    private static int? ComputeDaysSinceModified(DateTime? modifiedUtc, DateTime referenceUtc)
    {
        if (!modifiedUtc.HasValue)
        {
            return null;
        }

        var mod = modifiedUtc.Value.Kind == DateTimeKind.Utc
            ? modifiedUtc.Value
            : modifiedUtc.Value.ToUniversalTime();
        var now = referenceUtc.Kind == DateTimeKind.Utc
            ? referenceUtc
            : referenceUtc.ToUniversalTime();
        return Math.Max(0, (int)(now - mod).TotalDays);
    }

    private static bool IsStrictDescendant(string path, string ancestor)
    {
        var prefix = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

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

    private static bool IsSafeWindowsTempOrDump(string path) =>
        ContainsPathSegmentSequence(path, @"\Windows\Temp", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\Windows\Minidump", exactEnd: false);

    private static bool IsKnownTempOrCachePath(string path) =>
        ContainsPathSegmentSequence(path, @"\AppData\Local\Temp", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\Windows\Temp", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\npm-cache", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\pip\cache", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\uv\cache", exactEnd: false) ||
        ContainsPathSegment(path, "Cache") ||
        ContainsPathSegment(path, "Code Cache") ||
        ContainsPathSegment(path, "GPUCache");

    private static bool IsExcludedGlobalNodeModules(string path) =>
        ContainsPathSegmentSequence(path, @"\AppData\Roaming\npm\node_modules", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\.vscode\extensions", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\.cursor\extensions", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\AppData\Local\Programs", exactEnd: false);

    private static bool IsDockerWslPath(string path) =>
        ContainsPathSegmentSequence(path, @"\AppData\Local\Docker", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\AppData\Local\wsl", exactEnd: false) ||
        ContainsPathSegmentSequence(path, @"\ProgramData\Docker", exactEnd: false) ||
        path.Contains(@"\AppData\Local\Packages\CanonicalGroupLimited.", StringComparison.OrdinalIgnoreCase);

    private static bool IsBrowserProfilePath(string path) =>
        path.Contains(@"\Google\Chrome\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\Microsoft\Edge\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\BraveSoftware\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\Mozilla\Firefox\Profiles\", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ActiveDatabaseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "db", "sqlite", "sqlite3", "mdf", "ldf", "ost", "pst"
    };

    private static readonly HashSet<string> SystemRootFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log.tmp"
    };

    private static readonly HashSet<string> PureBuildCacheDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".next", ".nuxt", ".svelte-kit", ".astro", ".vite", ".parcel-cache",
        ".turbo", ".angular", ".expo", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache"
    };

    private static readonly HashSet<string> BrowserCacheDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "cache2"
    };

    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "msi", "exe", "msix", "cab"
    };

    private static List<IClassificationRule> BuildDefaultRules() =>
    [
        // === PROTECTED (Priority 950–1000, NEVER deletable directly) ===
        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.winsxs",
                "Windows Component Store (WinSxS)",
                "Protects the Windows Side-by-Side component store.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.PathContains,
                @"\Windows\WinSxS",
                null, null, true, true, false, 0.99,
                "Windows Component Store required for updates, repairs, and installed OS features.",
                "Manually deleting WinSxS breaks Windows Update, DISM, and system stability.",
                "Use Disk Cleanup or DISM instead of deleting files manually.",
                "Dism.exe /Online /Cleanup-Image /StartComponentCleanup",
                true, true, 990),
            (ctx, path, _) => ContainsPathSegmentSequence(path, @"\Windows\WinSxS", exactEnd: false)
                ? MakeResult("builtin.protected.winsxs", "Windows Component Store (WinSxS)",
                    DeletabilityCategory.Protected, 0.99,
                    "Windows Component Store required for updates, repairs, and installed OS features.",
                    "Manually deleting WinSxS breaks Windows Update, DISM, and system stability.",
                    "Use Disk Cleanup or DISM instead of deleting files manually.",
                    "Dism.exe /Online /Cleanup-Image /StartComponentCleanup",
                    false, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.windows-core",
                "Windows Operating System Files",
                "Protects System32, SysWOW64, servicing, Boot, Installer, and other core Windows directories.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.PathContains,
                @"\Windows\",
                null, null, true, true, false, 0.99,
                "Core Windows operating system folder or system binary.",
                "Deleting Windows OS files can render the PC unbootable or break installed apps.",
                "Do not delete manually. Use Windows Settings → System → Storage → Cleanup recommendations.",
                null,
                true, true, 980),
            (ctx, path, _) =>
            {
                if (!ContainsRootPrefix(path, @"\Windows\") || IsSafeWindowsTempOrDump(path))
                {
                    return null;
                }

                return MakeResult("builtin.protected.windows-core", "Windows Operating System Files",
                    DeletabilityCategory.Protected, 0.99,
                    "Core Windows operating system folder or system binary.",
                    "Deleting Windows OS files can render the PC unbootable or break installed apps.",
                    "Do not delete manually. Use Windows Settings → System → Storage → Cleanup recommendations.",
                    null, false, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.system-root-files",
                "System Memory & Hibernation Files",
                "Protects pagefile.sys, hiberfil.sys, swapfile.sys, and DumpStack.log.tmp at drive root.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.PathContains,
                @"pagefile.sys",
                null, null, false, true, false, 0.99,
                "Windows virtual memory, hibernation, or kernel dump file.",
                "Managed directly by Windows; cannot and should not be deleted manually.",
                "Manage virtual memory in System Properties, or disable hibernation with powercfg if unused.",
                "powercfg /h off",
                true, true, 975),
            (ctx, path, _) =>
            {
                if (ctx.Entry.IsDirectory || !SystemRootFileNames.Contains(ctx.Entry.Name))
                {
                    return null;
                }

                var isDriveRootFile = path.Length > 3 && path[1] == ':' && path[2] == '\\' && path.IndexOf('\\', 3) < 0;
                if (!isDriveRootFile)
                {
                    return null;
                }

                var isHiber = ctx.Entry.Name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase);
                return MakeResult("builtin.protected.system-root-files", "System Memory & Hibernation Files",
                    DeletabilityCategory.Protected, 0.99,
                    "Windows virtual memory, hibernation, or kernel crash-stack file at drive root.",
                    "Managed directly by the Windows kernel; manual deletion is blocked and unsafe.",
                    isHiber
                        ? "Only disable hibernation via elevated powercfg if you never use Hibernate or Fast Startup."
                        : "Adjust virtual memory paging file size in Windows System Properties if needed.",
                    isHiber ? "powercfg /h off" : null,
                    false, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.program-files",
                "Installed Programs (Program Files)",
                "Protects Program Files and Program Files (x86), including WSL runtime images.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.PathContains,
                @"\Program Files",
                null, null, true, true, false, 0.96,
                "Installed application binaries managed by Windows or vendor installers.",
                "Manually deleting Program Files leaves broken shortcuts, services, and registry entries.",
                "Uninstall unused software via Windows Settings → Apps → Installed apps.",
                null,
                true, true, 970),
            (ctx, path, _) =>
            {
                if (!ContainsPathSegment(path, "Program Files") && !ContainsPathSegment(path, "Program Files (x86)"))
                {
                    return null;
                }

                return MakeResult("builtin.protected.program-files", "Installed Programs (Program Files)",
                    DeletabilityCategory.Protected, 0.96,
                    "Installed application binaries managed by Windows or vendor installers.",
                    "Manually deleting Program Files leaves broken shortcuts, services, and registry entries.",
                    "Uninstall unused software via Windows Settings → Apps → Installed apps.",
                    null, false, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.active-databases",
                "Active Databases & Registry Hives",
                "Protects .db, .sqlite, .mdf, .ldf, .ost, .pst, NTUSER.DAT, and UsrClass.dat outside temp/cache folders.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.FileExtensionInFolder,
                "db,sqlite,sqlite3,mdf,ldf,ost,pst",
                null, null, false, true, false, 0.93,
                "Database file or Windows user registry hive that may hold persistent application state.",
                "Deleting active databases or registry hives causes permanent data loss or profile corruption.",
                "Do not delete directly. Use the owning application's backup, archive, or compact feature.",
                null,
                true, true, 960),
            (ctx, path, _) =>
            {
                if (ctx.Entry.IsDirectory || IsKnownTempOrCachePath(path))
                {
                    return null;
                }

                var isHive = ctx.Entry.Name.Equals("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ||
                             ctx.Entry.Name.Equals("UsrClass.dat", StringComparison.OrdinalIgnoreCase);
                var ext = ctx.Entry.Extension ?? PathUtil.GetExtension(ctx.Entry.Name);
                if (!isHive && !ActiveDatabaseExtensions.Contains(ext))
                {
                    return null;
                }

                return MakeResult("builtin.protected.active-databases", "Active Databases & Registry Hives",
                    DeletabilityCategory.Protected, 0.93,
                    isHive
                        ? "Windows user profile registry hive."
                        : $"Application database or mail store file (.{ext}).",
                    "Deleting active databases or registry hives causes permanent data loss or profile corruption.",
                    "Do not delete directly. Use the owning application's backup, archive, or compact feature.",
                    null, false, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.protected.global-tools",
                "Global CLI Tools & Editor Extensions",
                "Protects global npm packages and VS Code / Cursor installed extensions.",
                DeletabilityCategory.Protected,
                ClassificationPatternKind.PathContains,
                @"\AppData\Roaming\npm\node_modules",
                null, null, true, true, false, 0.92,
                "Globally installed CLI tools or IDE extensions.",
                "Deleting manually breaks installed command-line tools and editor extensions.",
                "Remove unwanted packages via `npm uninstall -g <pkg>` or the editor's Extensions view.",
                null,
                true, true, 950),
            (ctx, path, _) =>
            {
                if (!ContainsPathSegmentSequence(path, @"\AppData\Roaming\npm\node_modules", exactEnd: false) &&
                    !ContainsPathSegmentSequence(path, @"\.vscode\extensions", exactEnd: false) &&
                    !ContainsPathSegmentSequence(path, @"\.cursor\extensions", exactEnd: false))
                {
                    return null;
                }

                return MakeResult("builtin.protected.global-tools", "Global CLI Tools & Editor Extensions",
                    DeletabilityCategory.Protected, 0.92,
                    "Globally installed CLI tools or IDE extensions.",
                    "Deleting manually breaks installed command-line tools and editor extensions.",
                    "Remove unwanted packages via the owning CLI (`npm uninstall -g`) or editor Extensions panel.",
                    null, false, false, ctx);
            }),

        // === SAFE TO DELETE (Priority 700–800) ===
        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.recycle-bin",
                "Windows Recycle Bin",
                "Files already deleted by the user waiting in $Recycle.Bin.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\$Recycle.Bin",
                null, null, true, true, false, 0.97,
                "Items already moved to the Windows Recycle Bin.",
                "Emptying permanently removes items you previously deleted.",
                "Empty via the Windows Recycle Bin after verifying nothing needs restoring.",
                null,
                true, true, 800),
            (ctx, path, _) => ContainsPathSegment(path, "$Recycle.Bin")
                ? MakeResult("builtin.safe.recycle-bin", "Windows Recycle Bin",
                    DeletabilityCategory.SafeToDelete, 0.97,
                    "Items already moved to the Windows Recycle Bin.",
                    "Emptying permanently removes items you previously deleted.",
                    "Empty via the Windows Recycle Bin after verifying nothing needs restoring.",
                    null, false, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.crash-dumps",
                "Crash Dumps & Minidumps",
                "Application crash dumps and Windows minidumps.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\CrashDumps",
                null, null, true, true, true, 0.94,
                "Diagnostic crash dump files generated after application or kernel errors.",
                "Safe to remove unless actively debugging a recent crash.",
                "Eligible for cleanup; old crash dumps are no longer needed for normal operation.",
                null,
                true, true, 790),
            (ctx, path, _) =>
            {
                if (!ContainsPathSegmentSequence(path, @"\AppData\Local\CrashDumps", exactEnd: false) &&
                    !ContainsPathSegmentSequence(path, @"\Windows\Minidump", exactEnd: false))
                {
                    return null;
                }

                return MakeResult("builtin.safe.crash-dumps", "Crash Dumps & Minidumps",
                    DeletabilityCategory.SafeToDelete, 0.94,
                    "Diagnostic crash dump files generated after application or kernel errors.",
                    "Safe to remove unless actively debugging a recent crash.",
                    "Eligible for cleanup; old crash dumps are no longer needed for normal operation.",
                    null, true, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.user-temp",
                "Temporary Files (Temp)",
                "User and system Temp directories.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\Temp",
                null, null, true, true, true, 0.91,
                "Files inside a designated Windows or user Temp directory.",
                "Safe to remove inactive files; files currently locked by running apps must be skipped.",
                "Eligible for cleanup (skip locked files in use by active processes).",
                null,
                true, true, 780),
            (ctx, path, _) =>
            {
                if (!EndsWithPath(path, @"\AppData\Local\Temp") &&
                    !ContainsPathSegmentSequence(path, @"\AppData\Local\Temp", exactEnd: false) &&
                    !EndsWithPath(path, @"\Windows\Temp") &&
                    !ContainsPathSegmentSequence(path, @"\Windows\Temp", exactEnd: false))
                {
                    return null;
                }

                return MakeResult("builtin.safe.user-temp", "Temporary Files (Temp)",
                    DeletabilityCategory.SafeToDelete, 0.91,
                    "Files inside a designated Windows or user Temp directory.",
                    "Safe to remove inactive files; files currently locked by running apps must be skipped.",
                    "Eligible for cleanup (skip locked files in use by active processes).",
                    null, true, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.pkg-download-caches",
                "Package Manager Download Caches",
                "Disposable download caches for npm, pnpm, Yarn, Bun, pip, uv, Conda, and NuGet http/v3 caches.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\npm-cache",
                null, null, true, false, true, 0.94,
                "Re-downloadable package manager download cache.",
                "Next install/restore may re-download packages from the internet (slightly slower once).",
                "Clear via the package manager's official CLI cache command or Phase 4 cleanup.",
                null,
                true, true, 750),
            (ctx, path, _) =>
            {
                if (!ctx.Entry.IsDirectory)
                {
                    return null;
                }

                var cmd =
                    EndsWithPath(path, @"\npm-cache") || ctx.Entry.Name.Equals(".npm", StringComparison.OrdinalIgnoreCase)
                        ? "npm cache clean --force"
                    : EndsWithPath(path, @"\pnpm\store") || ctx.Entry.Name.Equals(".pnpm-store", StringComparison.OrdinalIgnoreCase)
                        ? "pnpm store prune"
                    : EndsWithPath(path, @"\Yarn\Cache") || EndsWithPath(path, @"\.yarn\cache")
                        ? "yarn cache clean"
                    : EndsWithPath(path, @"\.bun\install\cache")
                        ? "bun pm cache rm"
                    : EndsWithPath(path, @"\pip\cache")
                        ? "pip cache purge"
                    : EndsWithPath(path, @"\uv\cache")
                        ? "uv cache clean"
                    : EndsWithPath(path, @"\conda\pkgs")
                        ? "conda clean --packages --tarballs"
                    : EndsWithPath(path, @"\NuGet\http-cache")
                        ? "dotnet nuget locals http-cache --clear"
                    : EndsWithPath(path, @"\NuGet\v3-cache")
                        ? "dotnet nuget locals http-cache --clear"
                    : null;

                if (cmd is null)
                {
                    return null;
                }

                return MakeResult("builtin.safe.pkg-download-caches", "Package Manager Download Caches",
                    DeletabilityCategory.SafeToDelete, 0.94,
                    "Disposable package manager download cache that is re-fetched automatically when needed.",
                    "No source code or installed project is lost; future offline installs may need internet access.",
                    "Clear using the suggested CLI command or review for cleanup.",
                    cmd, true, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.stale-build-caches",
                "Stale Regenerable Build Caches (> 90 days)",
                "Pure framework/compiler caches (.next, .vite, .turbo, __pycache__, etc.) unused for >= 90 days.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.FolderNameExact,
                ".next,.vite,.turbo,.parcel-cache,.nuxt,.svelte-kit,.astro,__pycache__,.pytest_cache,.mypy_cache,.ruff_cache",
                null, StaleBuildDaysThreshold, true, false, true, 0.90,
                "Pure regenerable build cache directory unused for over 3 months.",
                "Regenerated automatically the next time you run the project's build or dev command.",
                "Recommended for cleanup; rebuild later with the suggested command if needed.",
                "npm run build",
                true, true, 720),
            (ctx, _, days) =>
            {
                if (!ctx.Entry.IsDirectory || !PureBuildCacheDirNames.Contains(ctx.Entry.Name))
                {
                    return null;
                }

                if (!days.HasValue || days.Value < StaleBuildDaysThreshold)
                {
                    return null;
                }

                var isPython = ctx.Entry.Name is "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache";
                var cmd = isPython ? null : "npm run build";
                return MakeResult("builtin.safe.stale-build-caches", "Stale Regenerable Build Caches (> 90 days)",
                    DeletabilityCategory.SafeToDelete, 0.90,
                    $"Pure regenerable build cache unused for {days.Value} days (> 3 months).",
                    "Zero source code impact; regenerated automatically on the next build or test run.",
                    "Recommended for cleanup to reclaim space from inactive projects.",
                    cmd, true, true, ctx);
            }),

        // === REVIEW BEFORE DELETING (Priority 500–650) ===
        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.docker-wsl-vhdx",
                "Docker / WSL2 Virtual Disks",
                "Identifies Docker/WSL2 VHDX disks and data folders (compact only, never delete manually).",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\Docker\wsl",
                null, null, true, true, false, 0.96,
                "WSL2 / Docker virtual disk containing Linux containers, images, or distro filesystems.",
                "Deleting a VHDX destroys all containers, volumes, and distro data inside it.",
                "Prune inside Docker/WSL first, then run `wsl --shutdown` and compact with Optimize-VHD or diskpart.",
                "wsl --shutdown",
                true, true, 650),
            (ctx, path, _) =>
            {
                var isWslDir = ctx.Entry.IsDirectory && (
                    EndsWithPath(path, @"\AppData\Local\Docker\wsl") ||
                    EndsWithPath(path, @"\AppData\Local\wsl") ||
                    EndsWithPath(path, @"\ProgramData\Docker"));
                var ext = ctx.Entry.Extension ?? PathUtil.GetExtension(ctx.Entry.Name);
                var isVhdx = !ctx.Entry.IsDirectory &&
                             (ext.Equals("vhdx", StringComparison.OrdinalIgnoreCase) || ext.Equals("vhd", StringComparison.OrdinalIgnoreCase)) &&
                             IsDockerWslPath(path);

                if (!isWslDir && !isVhdx)
                {
                    return null;
                }

                return MakeResult("builtin.review.docker-wsl-vhdx", "Docker / WSL2 Virtual Disks",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.96,
                    "Docker or WSL2 virtual disk image storing guest filesystem state.",
                    "Deleting files inside WSL does NOT automatically shrink the host VHDX. Manual deletion destroys all data.",
                    "Run `docker system prune` / clean inside WSL, then shut down WSL and compact the VHDX.",
                    "wsl --shutdown",
                    false, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.vs-installer-cache",
                "Visual Studio Installer Cache",
                "Visual Studio package download payloads under ProgramData.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\ProgramData\Microsoft\VisualStudio\Packages",
                null, null, true, false, false, 0.92,
                "Visual Studio Installer offline/repair payload cache.",
                "Manual deletion can break Visual Studio repairs, updates, or uninstalls.",
                "Manage or reduce cached payloads through Visual Studio Installer rather than deleting manually.",
                null,
                true, true, 640),
            (ctx, path, _) => ctx.Entry.IsDirectory && EndsWithPath(path, @"\ProgramData\Microsoft\VisualStudio\Packages")
                ? MakeResult("builtin.review.vs-installer-cache", "Visual Studio Installer Cache",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.92,
                    "Visual Studio Installer offline/repair payload cache.",
                    "Manual deletion can break Visual Studio repairs, updates, or uninstalls.",
                    "Manage or reduce cached payloads through Visual Studio Installer rather than deleting manually.",
                    null, false, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.node-modules",
                "Project Dependencies (node_modules)",
                "Local Node.js/React project node_modules folders (reinstallable via lockfile).",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                "node_modules",
                null, null, true, false, true, 0.90,
                "Local JavaScript/TypeScript project dependencies reinstallable from package.json.",
                "Project cannot run or build until dependencies are reinstalled with npm/pnpm/yarn.",
                "Safe to remove for inactive projects; restore anytime using `npm install`.",
                "npm install",
                true, true, 620),
            (ctx, path, days) =>
            {
                if (!ctx.Entry.IsDirectory || !ctx.Entry.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || IsExcludedGlobalNodeModules(path))
                {
                    return null;
                }

                var isStale = days.HasValue && days.Value >= StaleBuildDaysThreshold;
                var reason = isStale
                    ? $"Local node_modules unused for {days!.Value} days (> 3 months); reinstallable from package.json."
                    : "Local node_modules folder; reinstallable from package.json & lockfile.";

                return MakeResult("builtin.review.node-modules", "Project Dependencies (node_modules)",
                    DeletabilityCategory.ReviewBeforeDeleting, isStale ? 0.93 : 0.88,
                    reason,
                    "The project will require `npm install` (or pnpm/yarn install) with internet access before running again.",
                    isStale ? "Stale project — recommended for cleanup. Reinstall later via CLI." : "Review if project is still active; delete if idle.",
                    "npm install",
                    true, isStale, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.active-build-outputs",
                "Rebuildable Build Outputs",
                "Recent web/python build caches and paired .NET bin/obj folders.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                "bin,obj,.next,.vite,.turbo,.parcel-cache,.nuxt,.svelte-kit,.astro,__pycache__,.dart_tool",
                null, null, true, false, true, 0.87,
                "Compiler or bundler output directory that can be rebuilt from source.",
                "Next build or run takes longer until compiled outputs are regenerated.",
                "Remove if disk space is needed; rebuild using the suggested command.",
                null,
                true, true, 600),
            (ctx, path, days) =>
            {
                if (!ctx.Entry.IsDirectory)
                {
                    return null;
                }

                var name = ctx.Entry.Name;
                string? cmd = null;
                string? reasonPrefix = null;

                if (PureBuildCacheDirNames.Contains(name))
                {
                    var isPython = name is "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache";
                    cmd = isPython ? null : "npm run build";
                    reasonPrefix = "Active framework or tool build cache";
                }
                else if (name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase))
                {
                    cmd = "flutter pub get";
                    reasonPrefix = "Dart/Flutter tool cache";
                }
                else if ((name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) &&
                         !ContainsPathSegment(path, "AppData") &&
                         !ContainsPathSegment(path, "ProgramData") &&
                         !ContainsPathSegment(path, ".local") &&
                         !ContainsPathSegmentSequence(path, @"\Android\Sdk", exactEnd: false) &&
                         ctx.Entry.ParentEntryId.HasValue &&
                         ctx.BuildOutputSiblings is not null &&
                         ctx.BuildOutputSiblings.Contains((ctx.Entry.ParentEntryId.Value, "bin")) &&
                         ctx.BuildOutputSiblings.Contains((ctx.Entry.ParentEntryId.Value, "obj")))
                {
                    cmd = "dotnet build";
                    reasonPrefix = "Paired .NET compiler output directory (bin/obj)";
                }

                if (reasonPrefix is null)
                {
                    return null;
                }

                var isStale = days.HasValue && days.Value >= StaleBuildDaysThreshold;
                var reason = isStale
                    ? $"{reasonPrefix} unused for {days!.Value} days (> 3 months)."
                    : $"{reasonPrefix}; regenerated automatically on next build.";

                return MakeResult("builtin.review.active-build-outputs", "Rebuildable Build Outputs",
                    DeletabilityCategory.ReviewBeforeDeleting, isStale ? 0.92 : 0.86,
                    reason,
                    "Compiled artifacts will be removed; no source code is affected.",
                    isStale ? "Stale build — recommended for cleanup. Rebuild via CLI when needed." : "Safe to clean when reclaiming space between builds.",
                    cmd, true, isStale, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.python-venv",
                "Python Virtual Environments",
                "Project .venv / venv folders outside AppData.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                ".venv,venv",
                null, null, true, false, true, 0.84,
                "Project-local Python virtual environment.",
                "Installed Python packages inside this venv will need to be reinstalled from requirements.txt.",
                "Review if project is inactive; recreate later using `python -m venv .venv && pip install -r requirements.txt`.",
                "python -m venv .venv && pip install -r requirements.txt",
                true, true, 580),
            (ctx, path, days) =>
            {
                if (!ctx.Entry.IsDirectory ||
                    (!ctx.Entry.Name.Equals(".venv", StringComparison.OrdinalIgnoreCase) && !ctx.Entry.Name.Equals("venv", StringComparison.OrdinalIgnoreCase)) ||
                    ContainsPathSegment(path, "AppData"))
                {
                    return null;
                }

                var isStale = days.HasValue && days.Value >= StaleBuildDaysThreshold;
                return MakeResult("builtin.review.python-venv", "Python Virtual Environments",
                    DeletabilityCategory.ReviewBeforeDeleting, isStale ? 0.88 : 0.82,
                    isStale ? $"Python virtual environment unused for {days!.Value} days (> 3 months)." : "Project-local Python virtual environment.",
                    "Make sure a requirements.txt or pyproject.toml exists before removing.",
                    isStale ? "Stale environment — recommended for cleanup." : "Review before deleting if you still run this Python project.",
                    "python -m venv .venv && pip install -r requirements.txt",
                    true, isStale, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.dev-caches",
                "Developer Tool Caches & AI Models",
                "NuGet global packages, Gradle, Maven, Cargo, Go modules, Flutter Pub, Ollama models, Hugging Face, Playwright, Android SDK.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\.nuget\packages",
                null, null, true, false, true, 0.85,
                "Shared developer package cache, SDK, or downloaded AI model weights.",
                "Re-downloading large SDKs, packages, or multi-GB model weights takes time and bandwidth.",
                "Clean selectively using the owning tool's CLI command.",
                null,
                true, true, 560),
            (ctx, path, _) =>
            {
                if (!ctx.Entry.IsDirectory)
                {
                    return null;
                }

                (string Name, string Reason, string Cmd)? match =
                    EndsWithPath(path, @"\.nuget\packages") ? ("NuGet Global Packages Cache", "Cached .NET NuGet packages re-downloaded on restore.", "dotnet nuget locals global-packages --clear")
                    : EndsWithPath(path, @"\.gradle\caches") || EndsWithPath(path, @"\.gradle\wrapper\dists") ? ("Gradle Cache", "Gradle dependency/wrapper cache re-downloaded on build.", "gradlew build")
                    : EndsWithPath(path, @"\.m2\repository") ? ("Maven Repository Cache", "Maven local repository re-downloaded on build.", "mvn dependency:resolve")
                    : EndsWithPath(path, @"\.cargo\registry") || EndsWithPath(path, @"\.cargo\git") ? ("Cargo Package Cache", "Rust Cargo package cache re-downloaded on build.", "cargo build")
                    : EndsWithPath(path, @"\go\pkg\mod") ? ("Go Module Cache", "Go module cache re-downloaded on build.", "go clean -modcache")
                    : EndsWithPath(path, @"\Pub\Cache") ? ("Dart / Flutter Pub Cache", "Pub package cache re-downloaded on pub get.", "flutter pub get")
                    : EndsWithPath(path, @"\.ollama\models") ? ("Ollama Model Storage", "Downloaded local LLM weights stored by Ollama.", "ollama list")
                    : EndsWithPath(path, @"\.cache\huggingface") ? ("Hugging Face Model Cache", "Downloaded Hugging Face model weights.", "huggingface-cli scan-cache")
                    : ctx.Entry.Name.Equals("ms-playwright", StringComparison.OrdinalIgnoreCase) || EndsWithPath(path, @"\.cache\puppeteer")
                        ? ("Headless Browser Binaries", "Playwright/Puppeteer downloaded browser binaries.", "npx playwright install")
                    : EndsWithPath(path, @"\Android\Sdk") ? ("Android SDK", "Android SDK platforms, build-tools, and emulator images.", "sdkmanager --list_installed")
                    : null;

                if (match is null)
                {
                    return null;
                }

                return MakeResult("builtin.review.dev-caches", match.Value.Name,
                    DeletabilityCategory.ReviewBeforeDeleting, 0.85,
                    match.Value.Reason,
                    "Deleting removes cached packages/models; re-downloading may consume significant bandwidth.",
                    "Inspect or prune using the suggested CLI command.",
                    match.Value.Cmd, true, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.browser-caches",
                "Browser Caches",
                "HTTP, shader, and compiled script caches under Chrome, Edge, Brave, or Firefox profiles.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\Google\Chrome\",
                null, null, true, false, true, 0.86,
                "Web browser disk cache inside a recognized browser profile.",
                "First load of visited websites will be slightly slower; bookmarks and logins are untouched.",
                "Close the browser before clearing or use the browser's built-in Clear Browsing Data dialog.",
                null,
                true, true, 540),
            (ctx, path, _) =>
            {
                if (!ctx.Entry.IsDirectory || !IsBrowserProfilePath(path) || !BrowserCacheDirNames.Contains(ctx.Entry.Name))
                {
                    return null;
                }

                return MakeResult("builtin.review.browser-caches", "Browser Caches",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.86,
                    "Web browser cache folder inside a known profile (Cache, Code Cache, GPUCache, etc.).",
                    "Sites reload slightly slower until re-cached. Passwords, cookies, and bookmarks are unaffected.",
                    "Close the browser first, then clear via browser settings or Phase 4 cleanup.",
                    null, true, false, ctx);
            }),

        // === ADDITIONAL LANGUAGE, FRAMEWORK, AI/ML & IDE CLEANUP RULES ===
        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.rust-cargo-cache",
                "Rust Cargo Registry & Git Cache",
                "Re-downloadable Rust Cargo crate archives, unpacked registry sources, and git checkouts.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\.cargo\registry\cache",
                null, null, true, false, true, 0.94,
                "Cargo package cache that is automatically re-downloaded on the next `cargo build`.",
                "Next `cargo build` will re-fetch crates from crates.io or git.",
                "Safe to delete or prune with cargo-cache.",
                "cargo clean",
                true, true, 760),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\.cargo\registry\cache", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.cargo\registry\src", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.cargo\git\checkouts", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.cargo\git\db", exactEnd: true))
                ? MakeResult("builtin.safe.rust-cargo-cache", "Rust Cargo Registry & Git Cache",
                    DeletabilityCategory.SafeToDelete, 0.94,
                    "Cargo registry/git cache that is re-downloaded automatically on `cargo build`.",
                    "Next Cargo build will re-download required crates.",
                    "Safe to delete.",
                    "cargo clean", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.rust-target",
                "Rust Build Output (target)",
                "Rust Cargo compiled build output directory (`target`).",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                "target",
                null, null, true, false, true, 0.80,
                "Compiled Rust/Maven project build output directory.",
                "Rebuilding the project will recompile all crates/artifacts from scratch.",
                "Run `cargo clean` inside the project or delete if stale.",
                "cargo clean",
                true, true, 610),
            (ctx, path, days) =>
            {
                if (!ctx.Entry.IsDirectory || !ctx.Entry.Name.Equals("target", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (ContainsRootPrefix(path, @"\Windows\") || ContainsRootPrefix(path, @"\Program Files"))
                {
                    return null;
                }

                var isStale = days.HasValue && days.Value >= StaleBuildDaysThreshold;
                return MakeResult("builtin.review.rust-target", "Rust / JVM Build Output (target)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.80,
                    isStale ? $"Build output `target` unused for {days!.Value} days (> 3 months); rebuildable." : "Compiled build output (`target`); rebuildable from source.",
                    "Next build will recompile dependencies and artifacts from scratch.",
                    "Run `cargo clean` (Rust) or `mvn clean` (Maven), or delete if no longer actively built.",
                    "cargo clean", true, isStale, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.go-cache",
                "Go Build & Module Cache",
                "Go compiler build cache (`go-build`) and downloaded module cache (`go\\pkg\\mod\\cache`).",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\go-build",
                null, null, true, false, true, 0.95,
                "Go build/module download cache that is regenerated automatically on `go build`.",
                "Next Go build will recompile or re-fetch cached modules.",
                "Run `go clean -cache` or delete directly.",
                "go clean -cache",
                true, true, 758),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\AppData\Local\go-build", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\go\pkg\mod\cache", exactEnd: true))
                ? MakeResult("builtin.safe.go-cache", "Go Build & Module Cache",
                    DeletabilityCategory.SafeToDelete, 0.95,
                    "Go build or module cache; regenerated automatically on next build.",
                    "Next `go build` will re-fetch or recompile cached packages.",
                    "Run `go clean -cache` or delete directly.",
                    "go clean -cache", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.go-mod",
                "Go Module Directory (go\\pkg\\mod)",
                "Downloaded Go module sources in `go\\pkg\\mod`.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\go\pkg\mod",
                null, null, true, false, true, 0.85,
                "Downloaded Go module packages; re-fetched automatically on `go mod download`.",
                "Next Go build will re-download module dependencies.",
                "Run `go clean -modcache` to cleanly remove read-only Go module files.",
                "go clean -modcache",
                true, true, 608),
            (ctx, path, _) => ctx.Entry.IsDirectory && ContainsPathSegmentSequence(path, @"\go\pkg\mod", exactEnd: true)
                ? MakeResult("builtin.review.go-mod", "Go Module Directory (go\\pkg\\mod)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.85,
                    "Downloaded Go modules; re-fetched automatically by Go toolchain.",
                    "Next Go build will re-download dependencies.",
                    "Prefer `go clean -modcache` since Go marks module files read-only.",
                    "go clean -modcache", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.jvm-caches",
                "Maven, Ivy, SBT & Gradle Daemon Caches",
                "Re-downloadable JVM dependency caches (`.m2\\repository`, `.ivy2\\cache`, `.sbt`, `.gradle\\daemon`, `.gradle\\wrapper\\dists`).",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\.m2\repository",
                null, null, true, false, true, 0.93,
                "JVM package manager cache that is re-downloaded automatically on build.",
                "Next Maven/Gradle/SBT build will re-download required JARs.",
                "Safe to delete.",
                "mvn dependency:purge-local-repository",
                true, true, 756),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\.m2\repository", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.ivy2\cache", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.sbt", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.gradle\daemon", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.gradle\wrapper\dists", exactEnd: true))
                ? MakeResult("builtin.safe.jvm-caches", "Maven, Ivy, SBT & Gradle Caches",
                    DeletabilityCategory.SafeToDelete, 0.93,
                    "Re-downloadable JVM build/dependency cache.",
                    "Next Maven/Gradle/SBT build will re-download dependencies.",
                    "Safe to delete.",
                    null, true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.flutter-pub-cache",
                "Flutter / Dart Pub Cache",
                "Downloaded Dart & Flutter packages (`AppData\\Local\\Pub\\Cache`, `.pub-cache`).",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\Pub\Cache",
                null, null, true, false, true, 0.94,
                "Dart/Flutter package cache; re-downloaded automatically on `flutter pub get`.",
                "Next `flutter pub get` will re-download packages.",
                "Safe to delete or run `dart pub cache clean`.",
                "flutter pub get",
                true, true, 754),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\AppData\Local\Pub\Cache", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.pub-cache", exactEnd: true))
                ? MakeResult("builtin.safe.flutter-pub-cache", "Flutter / Dart Pub Cache",
                    DeletabilityCategory.SafeToDelete, 0.94,
                    "Dart/Flutter package cache; re-downloaded on `flutter pub get`.",
                    "Next `flutter pub get` will re-download packages.",
                    "Safe to delete.",
                    "flutter pub get", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.dart-tool",
                "Flutter / Dart Tool Cache (.dart_tool)",
                "Project-local `.dart_tool` cache directory.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                ".dart_tool",
                null, null, true, false, true, 0.88,
                "Project-local Dart/Flutter tool cache; regenerated by `flutter pub get`.",
                "Run `flutter pub get` before running the project again.",
                "Run `flutter clean && flutter pub get` or delete if stale.",
                "flutter clean && flutter pub get",
                true, true, 606),
            (ctx, _, days) => ctx.Entry.IsDirectory && ctx.Entry.Name.Equals(".dart_tool", StringComparison.OrdinalIgnoreCase)
                ? MakeResult("builtin.review.dart-tool", "Flutter / Dart Tool Cache (.dart_tool)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.88,
                    "Project-local `.dart_tool` cache; regenerated by `flutter pub get`.",
                    "Requires `flutter pub get` before next build.",
                    "Safe to clean on inactive projects.",
                    "flutter clean && flutter pub get", true, days.HasValue && days.Value >= StaleBuildDaysThreshold, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.electron-cache",
                "Electron & Electron-Builder Cache",
                "Downloaded Electron binaries cached in AppData\\Local.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\electron\Cache",
                null, null, true, false, true, 0.93,
                "Cached Electron binaries; re-downloaded automatically on build.",
                "Next Electron build will re-download required Electron binaries.",
                "Safe to delete.",
                null,
                true, true, 752),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\AppData\Local\electron\Cache", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\AppData\Local\electron-builder\Cache", exactEnd: true))
                ? MakeResult("builtin.safe.electron-cache", "Electron & Electron-Builder Cache",
                    DeletabilityCategory.SafeToDelete, 0.93,
                    "Cached Electron binaries; re-downloaded automatically on build.",
                    "Next Electron build will re-download required binaries.",
                    "Safe to delete.",
                    null, true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.e2e-browser-caches",
                "Playwright & Cypress Browser Caches",
                "Downloaded headless browser binaries for Playwright and Cypress.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\ms-playwright",
                null, null, true, false, true, 0.88,
                "Downloaded E2E testing browser binaries (Playwright / Cypress).",
                "E2E tests will require re-downloading browsers (`npx playwright install`).",
                "Remove if you no longer run Playwright/Cypress tests or want to prune old browser versions.",
                "npx playwright install",
                true, true, 604),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\AppData\Local\ms-playwright", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\AppData\Local\Cypress\Cache", exactEnd: true))
                ? MakeResult("builtin.review.e2e-browser-caches", "Playwright & Cypress Browser Caches",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.88,
                    "Downloaded headless browser binaries for Playwright/Cypress.",
                    "Requires `npx playwright install` or `npx cypress install` to re-download.",
                    "Review and remove if unused.",
                    "npx playwright install", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.vcpkg-archives",
                "vcpkg Binary Archives Cache",
                "Cached vcpkg binary archives (`AppData\\Local\\vcpkg\\archives`).",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\vcpkg\archives",
                null, null, true, false, true, 0.93,
                "vcpkg binary cache; rebuilt or re-downloaded automatically.",
                "Next vcpkg install will rebuild packages from source if not cached.",
                "Safe to delete.",
                null,
                true, true, 750),
            (ctx, path, _) => ctx.Entry.IsDirectory && ContainsPathSegmentSequence(path, @"\AppData\Local\vcpkg\archives", exactEnd: true)
                ? MakeResult("builtin.safe.vcpkg-archives", "vcpkg Binary Archives Cache",
                    DeletabilityCategory.SafeToDelete, 0.93,
                    "vcpkg binary cache; regenerated automatically on install.",
                    "Next vcpkg build may take longer to recompile.",
                    "Safe to delete.",
                    null, true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.cpp-build-caches",
                "C/C++ Conan & CMake Build Folders",
                "Conan package cache and CMake build output directories (`cmake-build-debug`, `cmake-build-release`).",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"cmake-build-",
                null, null, true, false, true, 0.84,
                "C/C++ Conan cache or CMake build output directory.",
                "Next CMake/Conan build will recompile dependencies from scratch.",
                "Run `conan remove \"*\" -c` or delete stale CMake build folders.",
                "conan remove \"*\" -c",
                true, true, 602),
            (ctx, path, days) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\.conan2\p", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.conan\data", exactEnd: true) ||
                 ctx.Entry.Name.Equals("cmake-build-debug", StringComparison.OrdinalIgnoreCase) ||
                 ctx.Entry.Name.Equals("cmake-build-release", StringComparison.OrdinalIgnoreCase))
                ? MakeResult("builtin.review.cpp-build-caches", "C/C++ Conan & CMake Build Folders",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.84,
                    "C/C++ Conan package cache or CMake build output.",
                    "Next build will recompile from source.",
                    "Delete if stale or run `conan remove \"*\" -c`.",
                    "conan remove \"*\" -c", true, days.HasValue && days.Value >= StaleBuildDaysThreshold, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.composer-cache",
                "PHP Composer Cache",
                "Downloaded PHP Composer package archives in AppData\\Local\\Composer.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Local\Composer",
                null, null, true, false, true, 0.94,
                "PHP Composer download cache; re-fetched automatically on `composer install`.",
                "Next `composer install` will re-download package archives.",
                "Run `composer clear-cache` or delete directly.",
                "composer clear-cache",
                true, true, 748),
            (ctx, path, _) => ctx.Entry.IsDirectory && ContainsPathSegmentSequence(path, @"\AppData\Local\Composer", exactEnd: true)
                ? MakeResult("builtin.safe.composer-cache", "PHP Composer Cache",
                    DeletabilityCategory.SafeToDelete, 0.94,
                    "PHP Composer download cache.",
                    "Next `composer install` will re-download archives.",
                    "Run `composer clear-cache` or delete directly.",
                    "composer clear-cache", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.php-elixir-deps",
                "PHP / Elixir Project Dependencies (vendor, _build, deps)",
                "Reinstallable project dependency/build folders (`vendor`, `_build`, `deps`).",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FolderNameExact,
                "vendor,_build,deps",
                null, null, true, false, true, 0.78,
                "Project dependency or build folder (`vendor`, `_build`, or `deps`).",
                "Reinstall with `composer install` or `mix deps.get && mix compile`.",
                "Review project activity before removing.",
                "composer install",
                true, true, 600),
            (ctx, path, days) =>
            {
                if (!ctx.Entry.IsDirectory ||
                    !(ctx.Entry.Name.Equals("vendor", StringComparison.OrdinalIgnoreCase) ||
                      ctx.Entry.Name.Equals("_build", StringComparison.OrdinalIgnoreCase) ||
                      ctx.Entry.Name.Equals("deps", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                if (ContainsRootPrefix(path, @"\Windows\") || ContainsRootPrefix(path, @"\Program Files"))
                {
                    return null;
                }

                var isElixir = ctx.Entry.Name.Equals("_build", StringComparison.OrdinalIgnoreCase) ||
                               ctx.Entry.Name.Equals("deps", StringComparison.OrdinalIgnoreCase);
                return MakeResult("builtin.review.php-elixir-deps", "PHP / Elixir Project Dependencies",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.78,
                    $"Project folder `{ctx.Entry.Name}`; reinstallable from lockfile.",
                    "Requires reinstalling dependencies before running the project.",
                    isElixir ? "Run `mix deps.get && mix compile` to restore." : "Run `composer install` to restore.",
                    isElixir ? "mix deps.get && mix compile" : "composer install",
                    true, days.HasValue && days.Value >= StaleBuildDaysThreshold, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.conda-pkgs",
                "Conda Package Cache",
                "Cached Conda tarballs and extracted packages (`\\.conda\\pkgs`).",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\.conda\pkgs",
                null, null, true, false, true, 0.93,
                "Conda package download cache; safe to clean with `conda clean --all`.",
                "Future Conda environment creation will re-download packages.",
                "Run `conda clean --all` or delete directly.",
                "conda clean --all",
                true, true, 746),
            (ctx, path, _) => ctx.Entry.IsDirectory && ContainsPathSegmentSequence(path, @"\.conda\pkgs", exactEnd: true)
                ? MakeResult("builtin.safe.conda-pkgs", "Conda Package Cache",
                    DeletabilityCategory.SafeToDelete, 0.93,
                    "Conda package cache; safe to clean.",
                    "Future Conda installs will re-download packages.",
                    "Run `conda clean --all` or delete directly.",
                    "conda clean --all", true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.ai-model-caches",
                "AI / ML Model Caches (HuggingFace, PyTorch, Whisper)",
                "Downloaded AI/ML model weights in `\\.cache\\huggingface`, `\\.cache\\torch`, and `\\.cache\\whisper`.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.PathContains,
                @"\.cache\huggingface",
                null, null, true, false, true, 0.88,
                "Downloaded AI/ML model weights cache (often multi-GB).",
                "Models will be re-downloaded (multi-GB) the next time an AI script loads them.",
                "Review which models you still use before deleting.",
                null,
                true, true, 598),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\.cache\huggingface", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.cache\torch", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\.cache\whisper", exactEnd: true))
                ? MakeResult("builtin.review.ai-model-caches", "AI / ML Model Caches (HuggingFace / PyTorch / Whisper)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.88,
                    "Cached AI/ML model weights; re-downloadable but often very large.",
                    "Next run of scripts using these models will re-download them.",
                    "Review before deleting to avoid re-downloading active models.",
                    null, true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.safe.ide-caches",
                "IDE Caches (JetBrains & VS Code)",
                "Regenerable IDE index/cache directories for JetBrains IDEs and VS Code.",
                DeletabilityCategory.SafeToDelete,
                ClassificationPatternKind.PathContains,
                @"\AppData\Roaming\Code\CachedData",
                null, null, true, false, true, 0.92,
                "IDE index or bytecode cache; automatically regenerated on next launch.",
                "Close the IDE before deleting; next startup will re-index projects.",
                "Close IDE, then delete safely.",
                null,
                true, true, 744),
            (ctx, path, _) => ctx.Entry.IsDirectory &&
                (ContainsPathSegmentSequence(path, @"\AppData\Roaming\Code\CachedData", exactEnd: true) ||
                 ContainsPathSegmentSequence(path, @"\AppData\Roaming\Code\Cache", exactEnd: true) ||
                 (path.Contains(@"\AppData\Local\JetBrains\", StringComparison.OrdinalIgnoreCase) &&
                  (ctx.Entry.Name.Equals("caches", StringComparison.OrdinalIgnoreCase) ||
                   ctx.Entry.Name.Equals("log", StringComparison.OrdinalIgnoreCase))))
                ? MakeResult("builtin.safe.ide-caches", "IDE Caches (JetBrains & VS Code)",
                    DeletabilityCategory.SafeToDelete, 0.92,
                    "Regenerable IDE cache/log directory.",
                    "Close the IDE first; next launch will rebuild caches.",
                    "Safe to delete while IDE is closed.",
                    null, true, false, ctx)
                : null),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.old-installers",
                "Old Installers in Downloads (> 90 days)",
                "Installer packages (.msi, .exe, .msix, .cab) in Downloads unused for >= 90 days.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FileExtensionInFolder,
                "msi,exe,msix,cab",
                @"\Downloads\", StaleBuildDaysThreshold, false, true, true, 0.72,
                "Older installer package sitting inside Downloads for over 3 months.",
                "If you need to reinstall this software offline later, you will have to re-download the installer.",
                "Review filename and remove if the application is already installed or no longer needed.",
                null,
                true, true, 520),
            (ctx, path, days) =>
            {
                if (ctx.Entry.IsDirectory || !days.HasValue || days.Value < StaleBuildDaysThreshold)
                {
                    return null;
                }

                if (!ContainsPathSegment(path, "Downloads"))
                {
                    return null;
                }

                var ext = ctx.Entry.Extension ?? PathUtil.GetExtension(ctx.Entry.Name);
                if (!InstallerExtensions.Contains(ext))
                {
                    return null;
                }

                return MakeResult("builtin.review.old-installers", "Old Installers in Downloads (> 90 days)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.72,
                    $"Installer file (.{ext}) in Downloads unmodified for {days.Value} days.",
                    "You will need to re-download this installer if you ever need it again.",
                    "Review before deleting to confirm it is not a portable app or hard-to-find installer.",
                    null, true, false, ctx);
            }),

        new LambdaClassificationRule(
            new ClassificationRuleDefinition(
                "builtin.review.old-logs",
                "Old Application Logs (> 90 days)",
                "Log files (.log) older than 90 days inside Logs, AppData\\Local, or ProgramData.",
                DeletabilityCategory.ReviewBeforeDeleting,
                ClassificationPatternKind.FileExtensionInFolder,
                "log",
                @"\Logs\", StaleBuildDaysThreshold, false, true, true, 0.74,
                "Historical application log file unmodified for over 3 months.",
                "Old diagnostic logs cannot be recovered if you need to audit historical events.",
                "Review before deleting if you retain logs for troubleshooting or compliance.",
                null,
                true, true, 500),
            (ctx, path, days) =>
            {
                if (ctx.Entry.IsDirectory || !days.HasValue || days.Value < StaleBuildDaysThreshold)
                {
                    return null;
                }

                var ext = ctx.Entry.Extension ?? PathUtil.GetExtension(ctx.Entry.Name);
                if (!ext.Equals("log", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var inLogFolder = ContainsPathSegment(path, "Logs") ||
                                  ContainsPathSegmentSequence(path, @"\AppData\Local", exactEnd: false) ||
                                  ContainsPathSegment(path, "ProgramData");
                if (!inLogFolder)
                {
                    return null;
                }

                return MakeResult("builtin.review.old-logs", "Old Application Logs (> 90 days)",
                    DeletabilityCategory.ReviewBeforeDeleting, 0.74,
                    $"Application log file (.log) unmodified for {days.Value} days.",
                    "Removes historical diagnostic history; does not affect running applications.",
                    "Review before deleting if logs are needed for auditing.",
                    null, true, false, ctx);
            })
    ];

    private static ClassificationResult MakeResult(
        string ruleId,
        string ruleName,
        DeletabilityCategory category,
        double confidence,
        string reason,
        string consequences,
        string recommendedAction,
        string? suggestedCommand,
        bool canDeleteDirectly,
        bool isStaleBuild,
        ClassificationContext ctx)
    {
        var days = ComputeDaysSinceModified(ctx.Entry.ModifiedUtc, ctx.ReferenceUtc);
        return new ClassificationResult(
            category,
            confidence,
            ToConfidenceLevel(confidence),
            ruleId,
            ruleName,
            reason,
            consequences,
            recommendedAction,
            suggestedCommand,
            canDeleteDirectly,
            isStaleBuild,
            days);
    }

    private sealed class LambdaClassificationRule(
        ClassificationRuleDefinition definition,
        Func<ClassificationContext, string, int?, ClassificationResult?> evaluator) : IClassificationRule
    {
        public string RuleId => definition.RuleId;
        public int Priority => definition.Priority;
        public ClassificationRuleDefinition Definition => definition;

        public ClassificationResult? Evaluate(ClassificationContext context)
        {
            var path = PathUtil.Normalize(context.Entry.FullPath);
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var days = ComputeDaysSinceModified(context.Entry.ModifiedUtc, context.ReferenceUtc);
            return evaluator(context, path, days);
        }
    }

    private sealed class CustomPatternRule(ClassificationRuleDefinition definition) : IClassificationRule
    {
        public string RuleId => definition.RuleId;
        public int Priority => definition.Priority;
        public ClassificationRuleDefinition Definition => definition;

        public ClassificationResult? Evaluate(ClassificationContext context)
        {
            if (context.Entry.IsDirectory && !definition.AppliesToDirectories)
            {
                return null;
            }

            if (!context.Entry.IsDirectory && !definition.AppliesToFiles)
            {
                return null;
            }

            var path = PathUtil.Normalize(context.Entry.FullPath);
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var days = ComputeDaysSinceModified(context.Entry.ModifiedUtc, context.ReferenceUtc);
            if (definition.MinAgeDays.HasValue && (!days.HasValue || days.Value < definition.MinAgeDays.Value))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(definition.RequiredParentPathContains) &&
                !path.Contains(definition.RequiredParentPathContains, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var matched = definition.PatternKind switch
            {
                ClassificationPatternKind.PathContains =>
                    path.Contains(definition.Pattern, StringComparison.OrdinalIgnoreCase),
                ClassificationPatternKind.PathPrefix =>
                    path.StartsWith(definition.Pattern, StringComparison.OrdinalIgnoreCase),
                ClassificationPatternKind.FolderNameExact =>
                    definition.Pattern.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Any(p => context.Entry.Name.Equals(p, StringComparison.OrdinalIgnoreCase)),
                ClassificationPatternKind.FileExtensionInFolder =>
                    !context.Entry.IsDirectory &&
                    definition.Pattern.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(e => e.TrimStart('.'))
                        .Any(e => (context.Entry.Extension ?? PathUtil.GetExtension(context.Entry.Name)).Equals(e, StringComparison.OrdinalIgnoreCase)),
                _ => false
            };

            if (!matched)
            {
                return null;
            }

            return new ClassificationResult(
                definition.Category,
                definition.Confidence,
                ToConfidenceLevel(definition.Confidence),
                definition.RuleId,
                definition.Name,
                definition.Reason,
                definition.Consequences,
                definition.RecommendedAction,
                definition.SuggestedCommand,
                definition.Category == DeletabilityCategory.Protected ? false : definition.CanDeleteDirectly,
                IsStaleBuild: false,
                DaysSinceModified: days);
        }
    }
}
