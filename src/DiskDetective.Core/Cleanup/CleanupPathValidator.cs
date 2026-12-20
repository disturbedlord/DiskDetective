using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Core.Cleanup;

/// <summary>
/// Pure safety validator ensuring cleanup operations never target invalid, unrooted,
/// drive-root, user-profile-root, virtual-disk, or protected OS paths.
/// </summary>
public static class CleanupPathValidator
{
    private static readonly HashSet<string> SystemRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log.tmp"
    };

    public static (bool IsValid, string? Error) ValidatePathScope(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return (false, "Path is empty.");
        }

        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return (false, "UNC and network paths are not allowed for cleanup.");
        }

        if (rawPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return (false, "Path contains invalid characters.");
        }

        // Reject traversal segments BEFORE normalizing away '..'.
        var rawSegments = rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Any(s => s == ".."))
        {
            return (false, "Relative parent traversal ('..') is not allowed in cleanup paths.");
        }

        if (!Path.IsPathFullyQualified(rawPath))
        {
            return (false, "Path must be fully qualified (e.g. C:\\...).");
        }

        var normalized = PathUtil.Normalize(rawPath);
        if (normalized.Length <= 3 || normalized[1] != ':' || normalized[2] != '\\')
        {
            return (false, "Drive root folders cannot be deleted.");
        }

        var segments = normalized[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return (false, "Drive root folders cannot be deleted.");
        }

        // Reject C:\Users and C:\Users\<name>
        if (segments[0].Equals("Users", StringComparison.OrdinalIgnoreCase) && segments.Length <= 2)
        {
            return (false, "User profile root folders cannot be deleted.");
        }

        // Reject drive-root system memory/hibernation files
        if (segments.Length == 1 && SystemRootFiles.Contains(segments[0]))
        {
            return (false, $"Windows system file '{segments[0]}' cannot be deleted manually.");
        }

        // Reject \Windows\ except \Windows\Temp and \Windows\Minidump
        if (segments[0].Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            var isSafeWindowsSubfolder = segments.Length >= 2 &&
                (segments[1].Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                 segments[1].Equals("Minidump", StringComparison.OrdinalIgnoreCase));
            if (!isSafeWindowsSubfolder)
            {
                return (false, "Protected Windows system directory cannot be deleted.");
            }
        }

        // Reject Program Files / Program Files (x86)
        if (segments[0].Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Program Files directories cannot be deleted directly. Use Windows Installed Apps.");
        }

        // Reject $Recycle.Bin
        if (segments[0].Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Empty the Recycle Bin via Windows rather than deleting $Recycle.Bin directly.");
        }

        // Reject VHDX/VHD virtual disks
        var ext = Path.GetExtension(normalized);
        if (ext.Equals(".vhdx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".vhd", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Virtual disk files (.vhdx/.vhd) cannot be deleted directly; prune and compact instead.");
        }

        return (true, null);
    }

    public static bool IsWithinApprovedCleanupCategory(ClassificationResult liveResult) =>
        liveResult.Category is DeletabilityCategory.SafeToDelete or DeletabilityCategory.ReviewBeforeDeleting &&
        liveResult.CanDeleteDirectly;
}
