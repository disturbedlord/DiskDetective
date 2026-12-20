using DiskDetective.Core.Enums;
using DiskDetective.Core.Models;

namespace DiskDetective.Core.Services;

/// <summary>
/// Compares two compact folder snapshots (Latest vs. Previous completed scan)
/// and produces deduplicated root-cause leaf lists for both growing and shrinking folders.
/// </summary>
public static class FolderGrowthAnalyzer
{
    public const long SnapshotThresholdBytes = 10L * 1024 * 1024; // 10 MiB
    public const double AncestorCollapseThreshold = 0.80;

    public static (IReadOnlyList<FolderGrowthItem> Growing, IReadOnlyList<FolderGrowthItem> Shrinking) Analyze(
        IReadOnlyList<FolderSnapshotEntry> previous,
        IReadOnlyList<FolderSnapshotEntry> latest,
        long minDeltaBytes = 25L * 1024 * 1024,
        int maxResults = 200,
        DateTime? referenceUtc = null)
    {
        var threshold = Math.Max(0, minDeltaBytes);
        var limit = Math.Max(1, maxResults);

        var prevMap = new Dictionary<string, FolderSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in previous)
        {
            var norm = PathUtil.Normalize(entry.FullPath);
            if (!IsEligibleFolder(norm))
            {
                continue;
            }

            prevMap[norm] = entry with { FullPath = norm };
        }

        var latestMap = new Dictionary<string, FolderSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in latest)
        {
            var norm = PathUtil.Normalize(entry.FullPath);
            if (!IsEligibleFolder(norm))
            {
                continue;
            }

            latestMap[norm] = entry with { FullPath = norm };
        }

        var allPaths = new HashSet<string>(prevMap.Keys, StringComparer.OrdinalIgnoreCase);
        allPaths.UnionWith(latestMap.Keys);

        var growingCandidates = new List<RawDelta>();
        var shrinkingCandidates = new List<RawDelta>();

        foreach (var path in allPaths)
        {
            prevMap.TryGetValue(path, out var prev);
            latestMap.TryGetValue(path, out var curr);

            var prevBytes = prev?.AllocatedSize ?? 0;
            var currBytes = curr?.AllocatedSize ?? 0;
            var delta = currBytes - prevBytes;

            if (Math.Abs(delta) < threshold || delta == 0)
            {
                continue;
            }

            double? pct = prevBytes > 0 ? (double)delta / prevBytes * 100.0 : null;
            var name = curr?.Name ?? prev?.Name ?? Path.GetFileName(path);
            if (string.IsNullOrEmpty(name))
            {
                name = path;
            }

            var raw = new RawDelta(
                FullPath: path,
                Name: name,
                Depth: CountSeparators(path),
                PreviousBytes: prevBytes,
                CurrentBytes: currBytes,
                DeltaBytes: delta,
                DeltaPercent: pct,
                PreviousLogicalBytes: prev?.LogicalSize ?? 0,
                CurrentLogicalBytes: curr?.LogicalSize ?? 0,
                PreviousFileCount: prev?.FileCount ?? 0,
                CurrentFileCount: curr?.FileCount ?? 0,
                ModifiedUtc: curr?.ModifiedUtc ?? prev?.ModifiedUtc,
                IsNew: prev is null && curr is not null,
                IsRemoved: curr is null && prev is not null);

            if (delta > 0)
            {
                growingCandidates.Add(raw);
            }
            else
            {
                shrinkingCandidates.Add(raw);
            }
        }

        var growing = CollapseAncestorsAndEnrich(growingCandidates, limit, referenceUtc);
        var shrinking = CollapseAncestorsAndEnrich(shrinkingCandidates, limit, referenceUtc);
        return (growing, shrinking);
    }

    private static IReadOnlyList<FolderGrowthItem> CollapseAncestorsAndEnrich(
        List<RawDelta> candidates,
        int maxResults,
        DateTime? referenceUtc)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        // Process deepest folders first so root-cause leaves are kept before evaluating ancestors.
        var ordered = candidates
            .OrderByDescending(c => c.Depth)
            .ThenByDescending(c => Math.Abs(c.DeltaBytes))
            .ToList();

        var kept = new List<RawDelta>();

        foreach (var candidate in ordered)
        {
            var descendants = kept
                .Where(k => IsStrictDescendant(k.FullPath, candidate.FullPath))
                .ToList();

            if (descendants.Count > 0)
            {
                // Sum only top-level kept descendants to avoid double-counting nested kept items.
                long explained = 0;
                for (var i = 0; i < descendants.Count; i++)
                {
                    var d = descendants[i];
                    var coveredByAnotherDescendant = false;
                    for (var j = 0; j < descendants.Count; j++)
                    {
                        if (i == j)
                        {
                            continue;
                        }

                        if (IsStrictDescendant(d.FullPath, descendants[j].FullPath))
                        {
                            coveredByAnotherDescendant = true;
                            break;
                        }
                    }

                    if (!coveredByAnotherDescendant)
                    {
                        explained += Math.Abs(d.DeltaBytes);
                    }
                }

                if (explained >= Math.Abs(candidate.DeltaBytes) * AncestorCollapseThreshold)
                {
                    continue;
                }
            }

            kept.Add(candidate);
        }

        var top = kept
            .OrderByDescending(c => Math.Abs(c.DeltaBytes))
            .ThenBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();

        var results = new List<FolderGrowthItem>(top.Count);
        foreach (var item in top)
        {
            var evalBytes = item.IsRemoved ? item.PreviousBytes : item.CurrentBytes;
            var evalLogical = item.IsRemoved ? item.PreviousLogicalBytes : item.CurrentLogicalBytes;
            var evalFiles = item.IsRemoved ? item.PreviousFileCount : item.CurrentFileCount;

            var syntheticEntry = new EntryView(
                ScanSessionId: 0,
                EntryId: 0,
                ParentEntryId: null,
                FullPath: item.FullPath,
                Name: item.Name,
                Extension: null,
                IsDirectory: true,
                LogicalSize: evalLogical,
                AllocatedSize: evalBytes,
                AllocatedSource: AllocatedSizeSource.Estimated,
                FileCount: evalFiles,
                SubdirectoryCount: 0,
                DirectFileCount: 0,
                DirectFileBytes: 0,
                CreatedUtc: null,
                ModifiedUtc: item.ModifiedUtc,
                Attributes: FileAttributes.Directory,
                Flags: EntryFlags.None);

            var artifact = RebuildableArtifactDetector.Evaluate(syntheticEntry, null, referenceUtc);

            results.Add(new FolderGrowthItem(
                item.FullPath,
                item.Name,
                item.PreviousBytes,
                item.CurrentBytes,
                item.DeltaBytes,
                item.DeltaPercent,
                item.PreviousFileCount,
                item.CurrentFileCount,
                item.ModifiedUtc,
                item.IsNew,
                item.IsRemoved,
                artifact));
        }

        return results;
    }

    private static bool IsEligibleFolder(string normalizedPath) =>
        !string.IsNullOrWhiteSpace(normalizedPath) && normalizedPath.Length > 3;

    private static bool IsStrictDescendant(string candidatePath, string ancestorPath)
    {
        if (candidatePath.Length <= ancestorPath.Length + 1)
        {
            return false;
        }

        return candidatePath.StartsWith(ancestorPath, StringComparison.OrdinalIgnoreCase)
               && candidatePath[ancestorPath.Length] == '\\';
    }

    private static int CountSeparators(string path)
    {
        var count = 0;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '\\')
            {
                count++;
            }
        }

        return count;
    }

    private sealed record RawDelta(
        string FullPath,
        string Name,
        int Depth,
        long PreviousBytes,
        long CurrentBytes,
        long DeltaBytes,
        double? DeltaPercent,
        long PreviousLogicalBytes,
        long CurrentLogicalBytes,
        long PreviousFileCount,
        long CurrentFileCount,
        DateTime? ModifiedUtc,
        bool IsNew,
        bool IsRemoved);
}
