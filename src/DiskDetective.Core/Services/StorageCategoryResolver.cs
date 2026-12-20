using DiskDetective.Core.Enums;

namespace DiskDetective.Core.Services;

public sealed record KnownFolders(
    string? WindowsDir,
    string? ProgramFiles,
    string? ProgramFilesX86,
    string? ProgramData,
    string? UsersRoot);

/// <summary>
/// Heuristic classifier that maps directories and files into high-level storage categories
/// based on known Windows locations, development tool caches, and Docker/WSL storage paths.
/// Precedence: DockerWsl > DevelopmentTools > explicit location category > inherited parent.
/// </summary>
public sealed class StorageCategoryResolver
{
    private static readonly HashSet<string> DevDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".nuget",
        ".gradle",
        ".m2",
        ".npm",
        "npm-cache",
        ".pnpm-store",
        ".cargo",
        ".rustup",
        ".android",
        ".ollama",
        ".next",
        ".nuxt",
        ".svelte-kit",
        ".astro",
        ".vite",
        ".parcel-cache",
        ".turbo",
        ".angular",
        ".expo",
        ".dart_tool",
        ".venv",
        "venv",
        "__pycache__",
        ".pytest_cache",
        ".mypy_cache",
        ".ruff_cache",
        "ms-playwright"
    };

    private static readonly string[] DevPathSuffixes =
    [
        @"\Android\Sdk",
        @"\Yarn\Cache",
        @"\go\pkg\mod",
        @"\pnpm\store",
        @"\pip\cache",
        @"\uv\cache",
        @"\conda\pkgs",
        @"\NuGet\v3-cache",
        @"\NuGet\http-cache",
        @"\Pub\Cache",
        @"\.cache\huggingface",
        @"\.cache\puppeteer",
        @"\.cache\ms-playwright"
    ];

    private static readonly HashSet<string> DockerWslDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "docker-desktop-data",
        "wsl"
    };

    private readonly string? _windowsDir;
    private readonly string? _programFiles;
    private readonly string? _programFilesX86;
    private readonly string? _programData;
    private readonly string? _usersRoot;
    private readonly string? _programDataDocker;
    private readonly string? _programDataDockerDesktop;
    private readonly string? _vsPackages;

    public StorageCategoryResolver(KnownFolders known)
    {
        _windowsDir = NormalizeOrNull(known.WindowsDir);
        _programFiles = NormalizeOrNull(known.ProgramFiles);
        _programFilesX86 = NormalizeOrNull(known.ProgramFilesX86);
        _programData = NormalizeOrNull(known.ProgramData);
        _usersRoot = NormalizeOrNull(known.UsersRoot);

        if (_programData is not null)
        {
            _programDataDocker = Path.Combine(_programData, "Docker");
            _programDataDockerDesktop = Path.Combine(_programData, "DockerDesktop");
            _vsPackages = Path.Combine(_programData, @"Microsoft\VisualStudio\Packages");
        }
    }

    public StorageCategory ResolveDirectory(string fullPath, string name, StorageCategory parentCategory, bool isRootLevel = false)
    {
        var normalized = PathUtil.Normalize(fullPath);

        // Highest precedence: Docker/WSL
        if (IsDockerWslPath(normalized, name))
        {
            return StorageCategory.DockerWsl;
        }

        // Second precedence: Development tools & caches
        if (IsDevelopmentToolPath(normalized, name))
        {
            return StorageCategory.DevelopmentTools;
        }

        // If parent is already DockerWsl or DevelopmentTools, keep it unless something more specific matches above.
        if (!isRootLevel && parentCategory is StorageCategory.DockerWsl or StorageCategory.DevelopmentTools)
        {
            return parentCategory;
        }

        if (_windowsDir is not null && PathUtil.IsSameOrUnder(normalized, _windowsDir))
        {
            return StorageCategory.Windows;
        }

        if ((_programFiles is not null && PathUtil.IsSameOrUnder(normalized, _programFiles)) ||
            (_programFilesX86 is not null && PathUtil.IsSameOrUnder(normalized, _programFilesX86)))
        {
            return StorageCategory.ProgramFiles;
        }

        if (_programData is not null && PathUtil.IsSameOrUnder(normalized, _programData))
        {
            return StorageCategory.ProgramData;
        }

        if (_usersRoot is not null && PathUtil.IsSameOrUnder(normalized, _usersRoot))
        {
            if (ContainsPathSegment(normalized, "AppData"))
            {
                return StorageCategory.AppData;
            }

            return StorageCategory.Users;
        }

        return isRootLevel ? StorageCategory.Other : parentCategory;
    }

    public StorageCategory ResolveFile(StorageCategory directoryCategory, string extension)
    {
        if (extension.Equals("vhdx", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals("vhd", StringComparison.OrdinalIgnoreCase))
        {
            return StorageCategory.DockerWsl;
        }

        return directoryCategory;
    }

    private bool IsDockerWslPath(string normalizedPath, string name)
    {
        if (DockerWslDirNames.Contains(name))
        {
            return true;
        }

        if (_programDataDocker is not null && PathUtil.IsSameOrUnder(normalizedPath, _programDataDocker))
        {
            return true;
        }

        if (_programDataDockerDesktop is not null && PathUtil.IsSameOrUnder(normalizedPath, _programDataDockerDesktop))
        {
            return true;
        }

        if (_usersRoot is not null && PathUtil.IsSameOrUnder(normalizedPath, _usersRoot))
        {
            if (MatchesUserAppDataPattern(normalizedPath, @"\AppData\Local\Docker") ||
                MatchesUserAppDataPattern(normalizedPath, @"\AppData\Local\wsl") ||
                MatchesUserAppDataPackagePrefix(normalizedPath, @"\AppData\Local\Packages\CanonicalGroupLimited."))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsDevelopmentToolPath(string normalizedPath, string name)
    {
        if (DevDirNames.Contains(name))
        {
            return true;
        }

        if (_vsPackages is not null && PathUtil.IsSameOrUnder(normalizedPath, _vsPackages))
        {
            return true;
        }

        foreach (var suffix in DevPathSuffixes)
        {
            if (normalizedPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Contains(suffix + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesUserAppDataPattern(string path, string segment)
    {
        var idx = path.IndexOf(segment, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return false;
        }

        var end = idx + segment.Length;
        return end == path.Length || path[end] == '\\';
    }

    private static bool MatchesUserAppDataPackagePrefix(string path, string prefix)
    {
        return path.Contains(prefix, StringComparison.OrdinalIgnoreCase);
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

    private static string? NormalizeOrNull(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : PathUtil.Normalize(path);
}
