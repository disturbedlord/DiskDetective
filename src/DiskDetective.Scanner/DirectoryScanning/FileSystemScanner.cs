using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Scanner.DirectoryScanning;

public sealed class FileSystemScanner : IDiskScanner
{
    private const FileAttributes AttrOffline = FileAttributes.Offline; // 0x1000
    private const FileAttributes AttrRecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes AttrRecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudPlaceholderMask = AttrOffline | AttrRecallOnOpen | AttrRecallOnDataAccess;

    private readonly IFileAllocationInfo _allocationInfo;
    private readonly StorageCategoryResolver _categoryResolver;
    private readonly ILogger<FileSystemScanner> _logger;

    public FileSystemScanner(
        IFileAllocationInfo allocationInfo,
        StorageCategoryResolver categoryResolver,
        ILogger<FileSystemScanner> logger)
    {
        _allocationInfo = allocationInfo;
        _categoryResolver = categoryResolver;
        _logger = logger;
    }

    public ScanResult Scan(
        long scanId,
        ScanOptions options,
        IScanSink sink,
        IProgress<ScanProgress>? progress,
        PauseToken pause,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(pause);

        var normalizedRoot = PathUtil.Normalize(options.RootPath);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            throw new ArgumentException("Scan root path cannot be empty.", nameof(options));
        }

        DirectoryInfo rootInfo;
        FileAttributes rootAttrs;
        DateTime? rootCreated;
        DateTime? rootModified;
        try
        {
            rootInfo = new DirectoryInfo(normalizedRoot);
            if (!rootInfo.Exists)
            {
                throw new IOException($"Directory or drive '{normalizedRoot}' does not exist or is not ready.");
            }

            rootAttrs = rootInfo.Attributes;
            rootCreated = SafeToUtc(rootInfo.CreationTimeUtc);
            rootModified = SafeToUtc(rootInfo.LastWriteTimeUtc);
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IOException($"Unable to access '{normalizedRoot}': {ex.Message}", ex);
        }

        var state = new ScanState(scanId, normalizedRoot, options, _allocationInfo, _categoryResolver, sink, _logger, pause, ct);
        var degree = options.MaxDegreeOfParallelism > 0
            ? options.MaxDegreeOfParallelism
            : Math.Min(4, Math.Max(1, Environment.ProcessorCount));

        _logger.LogInformation(
            "Starting scan {ScanId} on {Root} (parallelism={Degree}, threshold={Threshold}, hardLinkMode={HardLinkMode})",
            scanId, normalizedRoot, degree, options.LargeFileThresholdBytes, options.HardLinkMode);

        var stopwatch = Stopwatch.StartNew();
        EventHandler<bool> pauseHandler = (_, isPaused) =>
        {
            if (isPaused)
            {
                stopwatch.Stop();
            }
            else
            {
                stopwatch.Start();
            }
        };
        pause.PauseStateChanged += pauseHandler;

        using var timer = progress is null
            ? null
            : new Timer(_ => ReportProgress(state, stopwatch, pause, progress), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));

        try
        {
            var rootCategory = _categoryResolver.ResolveDirectory(normalizedRoot, rootInfo.Name, StorageCategory.Other, isRootLevel: true);
            var rootContext = new DirContext(
                normalizedRoot,
                string.IsNullOrEmpty(rootInfo.Name) ? normalizedRoot : rootInfo.Name,
                state.NextEntryId(), // 1
                ParentEntryId: null,
                Depth: 0,
                rootCategory,
                rootAttrs,
                rootCreated,
                rootModified);

            state.ScanDirectory(rootContext, degree);

            stopwatch.Stop();
            var finalStatus = ScanStatus.Completed;
            progress?.Report(state.BuildProgress(finalStatus, stopwatch.Elapsed));

            var result = state.BuildResult(stopwatch.Elapsed);
            _logger.LogInformation(
                "Completed scan {ScanId} on {Root}: {Files:N0} files, {Dirs:N0} dirs, {Logical} logical, {Allocated} allocated, {Errors:N0} errors, {Skipped:N0} skipped in {Elapsed:0.0}s ({Fps:0.0} files/s)",
                scanId, normalizedRoot, result.Files, result.Directories,
                PathUtil.FormatBytes(result.LogicalBytes), PathUtil.FormatBytes(result.AllocatedBytes),
                result.Errors, result.Skipped, result.Elapsed.TotalSeconds,
                result.Elapsed.TotalSeconds > 0 ? result.Files / result.Elapsed.TotalSeconds : 0);

            return result;
        }
        finally
        {
            pause.PauseStateChanged -= pauseHandler;
            stopwatch.Stop();
        }
    }

    private static void ReportProgress(ScanState state, Stopwatch stopwatch, PauseToken pause, IProgress<ScanProgress> progress)
    {
        var status = pause.IsPaused ? ScanStatus.Paused : ScanStatus.Running;
        progress.Report(state.BuildProgress(status, stopwatch.Elapsed));
    }

    private static DateTime? SafeToUtc(DateTime dt)
    {
        if (dt.Year <= 1601)
        {
            return null;
        }

        return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
    }

    private sealed class ScanState
    {
        private readonly long _scanId;
        private readonly ScanOptions _options;
        private readonly IFileAllocationInfo _alloc;
        private readonly StorageCategoryResolver _resolver;
        private readonly IScanSink _sink;
        private readonly ILogger _logger;
        private readonly PauseToken _pause;
        private readonly CancellationToken _ct;
        private readonly long _clusterSize;
        private readonly string[] _excludedPaths;
        private readonly string? _windowsDir;

        private readonly ConcurrentDictionary<FileIdentity, byte> _seenHardLinks = new();
        private readonly ConcurrentDictionary<string, StatCounter> _extensionStats = new(StringComparer.OrdinalIgnoreCase);
        private readonly StatCounter[] _categoryStats;

        private long _entryIdCounter;
        private long _filesScanned;
        private long _dirsScanned;
        private long _logicalBytes;
        private long _allocatedBytes;
        private long _errorCount;
        private long _skippedCount;
        private string? _currentPath;

        public ScanState(
            long scanId,
            string normalizedRoot,
            ScanOptions options,
            IFileAllocationInfo alloc,
            StorageCategoryResolver resolver,
            IScanSink sink,
            ILogger logger,
            PauseToken pause,
            CancellationToken ct)
        {
            _scanId = scanId;
            _options = options;
            _alloc = alloc;
            _resolver = resolver;
            _sink = sink;
            _logger = logger;
            _pause = pause;
            _ct = ct;
            _clusterSize = Math.Max(0, alloc.GetClusterSize(PathUtil.GetDriveRoot(normalizedRoot)));
            _excludedPaths = (options.ExcludedPaths ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(PathUtil.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _windowsDir = string.IsNullOrWhiteSpace(options.WindowsDirectory)
                ? null
                : PathUtil.Normalize(options.WindowsDirectory);

            var categories = Enum.GetValues<StorageCategory>();
            _categoryStats = new StatCounter[categories.Length];
            for (var i = 0; i < _categoryStats.Length; i++)
            {
                _categoryStats[i] = new StatCounter();
            }
        }

        public long NextEntryId() => Interlocked.Increment(ref _entryIdCounter);

        public DirTotals ScanDirectory(DirContext ctx, int parallelDegree)
        {
            _pause.WaitIfPaused(_ct);
            _ct.ThrowIfCancellationRequested();
            Volatile.Write(ref _currentPath, ctx.Path);

            // Check excluded paths
            if (IsExcluded(ctx.Path))
            {
                Interlocked.Increment(ref _skippedCount);
                EmitIssue(ctx.Path, ScanIssueKind.Excluded, "Directory is in the excluded list.");
                _sink.WriteEntry(new ScanEntryRecord(
                    ctx.EntryId, ctx.ParentEntryId, ctx.Path, ctx.Name, Extension: null,
                    IsDirectory: true, LogicalSize: 0, AllocatedSize: 0, AllocatedSizeSource.Exact,
                    FileCount: 0, SubdirectoryCount: 0, DirectFileCount: 0, DirectFileBytes: 0,
                    ctx.CreatedUtc, ctx.ModifiedUtc, ctx.Attributes, EntryFlags.Excluded));
                return default;
            }

            if (ctx.Depth > _options.MaxDepth)
            {
                Interlocked.Increment(ref _errorCount);
                EmitIssue(ctx.Path, ScanIssueKind.MaxDepthExceeded, $"Exceeded maximum directory depth ({_options.MaxDepth}).");
                _sink.WriteEntry(new ScanEntryRecord(
                    ctx.EntryId, ctx.ParentEntryId, ctx.Path, ctx.Name, Extension: null,
                    IsDirectory: true, LogicalSize: 0, AllocatedSize: 0, AllocatedSizeSource.Unavailable,
                    FileCount: 0, SubdirectoryCount: 0, DirectFileCount: 0, DirectFileBytes: 0,
                    ctx.CreatedUtc, ctx.ModifiedUtc, ctx.Attributes, EntryFlags.Incomplete));
                return new DirTotals { Incomplete = true, WorstSource = AllocatedSizeSource.Unavailable };
            }

            var flags = EntryFlags.None;
            long logicalTotal = 0;
            long allocatedTotal = 0;
            long fileCount = 0;
            long directFileCount = 0;
            long directFileBytes = 0;
            long subDirCount = 0;
            var worstSource = AllocatedSizeSource.Exact;
            var maxModified = ctx.ModifiedUtc;
            var hadError = false;
            var childDirs = new List<DirContext>();

            IEnumerator<RawEntry>? enumerator = null;
            try
            {
                var enumerable = new FileSystemEnumerable<RawEntry>(
                    ctx.Path,
                    static (ref FileSystemEntry entry) => new RawEntry(
                        entry.FileName.ToString(),
                        entry.IsDirectory,
                        entry.Attributes,
                        entry.IsDirectory ? 0 : entry.Length,
                        entry.CreationTimeUtc.UtcDateTime,
                        entry.LastWriteTimeUtc.UtcDateTime),
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        IgnoreInaccessible = false,
                        AttributesToSkip = 0,
                        ReturnSpecialDirectories = false
                    });

                enumerator = enumerable.GetEnumerator();
            }
            catch (Exception ex) when (IsRecoverableFsException(ex))
            {
                RecordFsError(ctx.Path, ex, ref flags, ref hadError);
            }

            if (enumerator is not null)
            {
                using (enumerator)
                {
                    while (true)
                    {
                        _pause.WaitIfPaused(_ct);
                        _ct.ThrowIfCancellationRequested();

                        RawEntry raw;
                        try
                        {
                            if (!enumerator.MoveNext())
                            {
                                break;
                            }

                            raw = enumerator.Current;
                        }
                        catch (Exception ex) when (IsRecoverableFsException(ex))
                        {
                            RecordFsError(ctx.Path, ex, ref flags, ref hadError);
                            break;
                        }

                        var childPath = ctx.Path.EndsWith('\\')
                            ? ctx.Path + raw.Name
                            : ctx.Path + "\\" + raw.Name;

                        var createdUtc = SafeToUtc(raw.CreationTimeUtc);
                        var modifiedUtc = SafeToUtc(raw.LastWriteTimeUtc);

                        if (raw.IsDirectory)
                        {
                            subDirCount++;
                            if ((raw.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                Interlocked.Increment(ref _skippedCount);
                                EmitIssue(childPath, ScanIssueKind.ReparsePointSkipped, "Skipped symbolic link, junction, or reparse point.");
                                _sink.WriteEntry(new ScanEntryRecord(
                                    NextEntryId(), ctx.EntryId, childPath, raw.Name, Extension: null,
                                    IsDirectory: true, LogicalSize: 0, AllocatedSize: 0, AllocatedSizeSource.Exact,
                                    FileCount: 0, SubdirectoryCount: 0, DirectFileCount: 0, DirectFileBytes: 0,
                                    createdUtc, modifiedUtc, raw.Attributes, EntryFlags.ReparsePointNotTraversed));
                                if (modifiedUtc > maxModified || maxModified is null)
                                {
                                    maxModified = modifiedUtc;
                                }
                                continue;
                            }

                            var childCategory = _resolver.ResolveDirectory(childPath, raw.Name, ctx.Category, isRootLevel: ctx.Depth == 0);
                            childDirs.Add(new DirContext(
                                childPath, raw.Name, NextEntryId(), ctx.EntryId, ctx.Depth + 1,
                                childCategory, raw.Attributes, createdUtc, modifiedUtc));
                        }
                        else
                        {
                            ProcessFile(
                                ctx, childPath, raw, createdUtc, modifiedUtc,
                                ref logicalTotal, ref allocatedTotal, ref worstSource,
                                ref fileCount, ref directFileCount, ref directFileBytes, ref maxModified);
                        }
                    }
                }
            }

            // Recurse into child directories
            if (childDirs.Count > 0)
            {
                if (ctx.Depth < 2 && parallelDegree > 1 && childDirs.Count > 1)
                {
                    var mergeLock = new object();
                    Parallel.ForEach(
                        childDirs,
                        new ParallelOptions { MaxDegreeOfParallelism = parallelDegree, CancellationToken = _ct },
                        child =>
                        {
                            var childTotals = ScanDirectory(child, parallelDegree);
                            lock (mergeLock)
                            {
                                MergeChildTotals(childTotals, ref logicalTotal, ref allocatedTotal, ref fileCount, ref subDirCount, ref worstSource, ref maxModified, ref hadError);
                            }
                        });
                }
                else
                {
                    foreach (var child in childDirs)
                    {
                        var childTotals = ScanDirectory(child, parallelDegree);
                        MergeChildTotals(childTotals, ref logicalTotal, ref allocatedTotal, ref fileCount, ref subDirCount, ref worstSource, ref maxModified, ref hadError);
                    }
                }
            }

            if (hadError)
            {
                flags |= EntryFlags.Incomplete;
            }
            else if (fileCount == 0 && subDirCount == 0)
            {
                flags |= EntryFlags.EmptyDirectory;
            }

            Interlocked.Increment(ref _dirsScanned);

            _sink.WriteEntry(new ScanEntryRecord(
                ctx.EntryId,
                ctx.ParentEntryId,
                ctx.Path,
                ctx.Name,
                Extension: null,
                IsDirectory: true,
                logicalTotal,
                allocatedTotal,
                worstSource,
                fileCount,
                subDirCount,
                directFileCount,
                directFileBytes,
                ctx.CreatedUtc,
                maxModified,
                ctx.Attributes,
                flags));

            return new DirTotals
            {
                LogicalSize = logicalTotal,
                AllocatedSize = allocatedTotal,
                WorstSource = worstSource,
                FileCount = fileCount,
                SubdirectoryCount = subDirCount,
                MaxModifiedUtc = maxModified,
                Incomplete = hadError
            };
        }

        private void ProcessFile(
            DirContext parent,
            string filePath,
            RawEntry raw,
            DateTime? createdUtc,
            DateTime? modifiedUtc,
            ref long logicalTotal,
            ref long allocatedTotal,
            ref AllocatedSizeSource worstSource,
            ref long fileCount,
            ref long directFileCount,
            ref long directFileBytes,
            ref DateTime? maxModified)
        {
            var fileFlags = EntryFlags.None;
            var logical = Math.Max(0L, raw.Length);
            long allocated;
            AllocatedSizeSource source;

            var isCloudPlaceholder = (raw.Attributes & CloudPlaceholderMask) != 0;
            if (isCloudPlaceholder)
            {
                // Never open or call size APIs on cloud placeholders to avoid triggering downloads.
                allocated = 0;
                source = AllocatedSizeSource.Estimated;
                fileFlags |= EntryFlags.CloudPlaceholder;
                Interlocked.Increment(ref _skippedCount);
                EmitIssue(filePath, ScanIssueKind.CloudPlaceholder, "Cloud placeholder file; skipped allocated-size check to prevent download.");
            }
            else if (!_options.SkipCompressionQueries && (raw.Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
            {
                if (_alloc.TryGetCompressedSize(filePath, out var compressedSize))
                {
                    allocated = compressedSize;
                    source = AllocatedSizeSource.Exact;
                }
                else
                {
                    allocated = logical;
                    source = AllocatedSizeSource.Unavailable;
                }
            }
            else if (_clusterSize > 0)
            {
                allocated = PathUtil.RoundUpToCluster(logical, _clusterSize);
                source = AllocatedSizeSource.Estimated;
            }
            else
            {
                allocated = logical;
                source = AllocatedSizeSource.Unavailable;
            }

            // Hard link deduplication
            long contribLogical = logical;
            long contribAllocated = allocated;
            if (!isCloudPlaceholder && ShouldCheckHardLinks(filePath))
            {
                if (_alloc.TryGetFileIdentity(filePath, out var identity, out var linkCount) && linkCount > 1)
                {
                    if (!_seenHardLinks.TryAdd(identity, 0))
                    {
                        fileFlags |= EntryFlags.HardLinkDuplicate;
                        contribLogical = 0;
                        contribAllocated = 0;
                    }
                }
            }

            var ext = PathUtil.GetExtension(raw.Name);
            var fileCategory = _resolver.ResolveFile(parent.Category, ext);

            fileCount++;
            directFileCount++;
            directFileBytes += contribLogical;
            logicalTotal += contribLogical;
            allocatedTotal += contribAllocated;
            if ((int)source > (int)worstSource)
            {
                worstSource = source;
            }

            if (modifiedUtc.HasValue && (!maxModified.HasValue || modifiedUtc.Value > maxModified.Value))
            {
                maxModified = modifiedUtc;
            }

            Interlocked.Increment(ref _filesScanned);
            Interlocked.Add(ref _logicalBytes, contribLogical);
            Interlocked.Add(ref _allocatedBytes, contribAllocated);

            _categoryStats[(int)fileCategory].Add(contribLogical, contribAllocated);
            var extCounter = _extensionStats.GetOrAdd(ext, static _ => new StatCounter());
            extCounter.Add(contribLogical, contribAllocated);

            if (_options.LargeFileThresholdBytes == 0 || logical >= _options.LargeFileThresholdBytes)
            {
                _sink.WriteEntry(new ScanEntryRecord(
                    NextEntryId(),
                    parent.EntryId,
                    filePath,
                    raw.Name,
                    ext,
                    IsDirectory: false,
                    logical,
                    allocated,
                    source,
                    FileCount: 1,
                    SubdirectoryCount: 0,
                    DirectFileCount: 0,
                    DirectFileBytes: 0,
                    createdUtc,
                    modifiedUtc,
                    raw.Attributes,
                    fileFlags));
            }
        }

        private bool ShouldCheckHardLinks(string filePath) => _options.HardLinkMode switch
        {
            HardLinkMode.All => true,
            HardLinkMode.WindowsDirectoryOnly => _windowsDir is not null && PathUtil.IsSameOrUnder(filePath, _windowsDir),
            _ => false
        };

        private bool IsExcluded(string path)
        {
            foreach (var excluded in _excludedPaths)
            {
                if (PathUtil.IsSameOrUnder(path, excluded))
                {
                    return true;
                }
            }

            return false;
        }

        private void RecordFsError(string path, Exception ex, ref EntryFlags flags, ref bool hadError)
        {
            hadError = true;
            flags |= EntryFlags.Incomplete;
            Interlocked.Increment(ref _errorCount);

            var kind = ex switch
            {
                UnauthorizedAccessException => ScanIssueKind.AccessDenied,
                DirectoryNotFoundException or FileNotFoundException => ScanIssueKind.NotFound,
                PathTooLongException => ScanIssueKind.PathTooLong,
                _ => ScanIssueKind.IoError
            };

            if (kind == ScanIssueKind.AccessDenied)
            {
                flags |= EntryFlags.AccessDenied;
            }

            EmitIssue(path, kind, ex.Message);
        }

        private void EmitIssue(string path, ScanIssueKind kind, string message)
        {
            _logger.LogDebug("Scan {ScanId} issue [{Kind}] on {Path}: {Message}", _scanId, kind, path, message);
            _sink.WriteIssue(new ScanIssue(path, kind, message, DateTimeOffset.UtcNow));
        }

        private static bool IsRecoverableFsException(Exception ex) =>
            ex is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException or PathTooLongException or IOException;

        private static void MergeChildTotals(
            in DirTotals child,
            ref long logicalTotal,
            ref long allocatedTotal,
            ref long fileCount,
            ref long subDirCount,
            ref AllocatedSizeSource worstSource,
            ref DateTime? maxModified,
            ref bool hadError)
        {
            logicalTotal += child.LogicalSize;
            allocatedTotal += child.AllocatedSize;
            fileCount += child.FileCount;
            subDirCount += child.SubdirectoryCount;
            if ((int)child.WorstSource > (int)worstSource)
            {
                worstSource = child.WorstSource;
            }

            if (child.MaxModifiedUtc.HasValue && (!maxModified.HasValue || child.MaxModifiedUtc.Value > maxModified.Value))
            {
                maxModified = child.MaxModifiedUtc;
            }

            if (child.Incomplete)
            {
                hadError = true;
            }
        }

        public ScanProgress BuildProgress(ScanStatus status, TimeSpan elapsed)
        {
            var files = Interlocked.Read(ref _filesScanned);
            var dirs = Interlocked.Read(ref _dirsScanned);
            var secs = elapsed.TotalSeconds;
            return new ScanProgress(
                _scanId,
                status,
                files,
                dirs,
                Interlocked.Read(ref _logicalBytes),
                Interlocked.Read(ref _allocatedBytes),
                Interlocked.Read(ref _errorCount),
                Interlocked.Read(ref _skippedCount),
                Volatile.Read(ref _currentPath),
                elapsed,
                secs > 0.05 ? files / secs : 0,
                secs > 0.05 ? dirs / secs : 0);
        }

        public ScanResult BuildResult(TimeSpan elapsed)
        {
            var categories = new List<CategoryUsage>();
            var catValues = Enum.GetValues<StorageCategory>();
            for (var i = 0; i < catValues.Length; i++)
            {
                var c = _categoryStats[i].Snapshot();
                if (c.Count > 0 || c.Logical > 0)
                {
                    categories.Add(new CategoryUsage(catValues[i], c.Count, c.Logical, c.Allocated));
                }
            }

            var extensions = _extensionStats
                .Select(kvp =>
                {
                    var s = kvp.Value.Snapshot();
                    return new ExtensionUsage(kvp.Key, s.Count, s.Logical, s.Allocated);
                })
                .OrderByDescending(e => e.LogicalBytes)
                .ToList();

            return new ScanResult(
                Interlocked.Read(ref _filesScanned),
                Interlocked.Read(ref _dirsScanned),
                Interlocked.Read(ref _logicalBytes),
                Interlocked.Read(ref _allocatedBytes),
                Interlocked.Read(ref _errorCount),
                Interlocked.Read(ref _skippedCount),
                elapsed,
                categories,
                extensions);
        }
    }

    private sealed class StatCounter
    {
        private long _count;
        private long _logical;
        private long _allocated;

        public void Add(long logical, long allocated)
        {
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _logical, logical);
            Interlocked.Add(ref _allocated, allocated);
        }

        public (long Count, long Logical, long Allocated) Snapshot() =>
            (Interlocked.Read(ref _count), Interlocked.Read(ref _logical), Interlocked.Read(ref _allocated));
    }

    private readonly record struct RawEntry(
        string Name,
        bool IsDirectory,
        FileAttributes Attributes,
        long Length,
        DateTime CreationTimeUtc,
        DateTime LastWriteTimeUtc);

    private readonly record struct DirContext(
        string Path,
        string Name,
        long EntryId,
        long? ParentEntryId,
        int Depth,
        StorageCategory Category,
        FileAttributes Attributes,
        DateTime? CreatedUtc,
        DateTime? ModifiedUtc);

    private struct DirTotals
    {
        public long LogicalSize;
        public long AllocatedSize;
        public AllocatedSizeSource WorstSource;
        public long FileCount;
        public long SubdirectoryCount;
        public DateTime? MaxModifiedUtc;
        public bool Incomplete;
    }
}
