using DiskDetective.Core.Models;

namespace DiskDetective.Infrastructure.ProcessTracing;

public sealed class ProcessActivityAggregator
{
    private const int MaxDirectoriesPerProcess = 32;
    private const int MaxRecentFilesPerProcess = 25;

    private readonly object _lock = new();
    private readonly Dictionary<int, ProcessBucket> _buckets = new();

    public long TotalBytesWritten
    {
        get
        {
            lock (_lock)
            {
                return _buckets.Values.Sum(b => b.BytesWritten);
            }
        }
    }

    public int ActiveProcessCount
    {
        get
        {
            lock (_lock)
            {
                return _buckets.Count;
            }
        }
    }

    public void RecordEtwWrite(
        int pid,
        string processName,
        string? exePath,
        string? filePath,
        long bytesWritten,
        DateTimeOffset utcNow)
    {
        if (pid <= 0 || bytesWritten < 0)
        {
            return;
        }

        lock (_lock)
        {
            var isSystemPid = pid == 4;
            var conf = isSystemPid ? AttributionConfidence.Low : AttributionConfidence.High;
            var src = isSystemPid ? "System (PID 4) — lazy/cached kernel flush" : "ETW Kernel FileIO";
            var bucket = GetOrCreateUnsafe(pid, processName, exePath, utcNow, conf, src);
            bucket.BytesWritten += bytesWritten;
            bucket.PendingBytesDelta += bytesWritten;
            bucket.WriteOperations++;
            bucket.PendingOpsDelta++;
            bucket.LastSeenUtc = utcNow;
            bucket.Confidence = conf;
            bucket.AttributionSource = src;

            if (!string.IsNullOrWhiteSpace(exePath) && string.IsNullOrWhiteSpace(bucket.ExecutablePath))
            {
                bucket.ExecutablePath = exePath;
            }

            if (!string.IsNullOrWhiteSpace(filePath))
            {
                bucket.DistinctFiles.Add(filePath);
                if (bucket.RecentFiles.Count == 0 || !bucket.RecentFiles[^1].Equals(filePath, StringComparison.OrdinalIgnoreCase))
                {
                    bucket.RecentFiles.Add(filePath);
                    if (bucket.RecentFiles.Count > MaxRecentFilesPerProcess)
                    {
                        bucket.RecentFiles.RemoveAt(0);
                    }
                }

                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    if (bucket.DirectoryBytes.TryGetValue(dir, out var existing))
                    {
                        bucket.DirectoryBytes[dir] = existing + Math.Max(1, bytesWritten);
                    }
                    else if (bucket.DirectoryBytes.Count < MaxDirectoriesPerProcess)
                    {
                        bucket.DirectoryBytes[dir] = Math.Max(1, bytesWritten);
                    }
                }
            }
        }
    }

    public void RecordIoCounterDelta(
        int pid,
        string processName,
        string? exePath,
        long deltaBytes,
        long deltaOps,
        DateTimeOffset utcNow)
    {
        if (pid <= 0 || (deltaBytes <= 0 && deltaOps <= 0))
        {
            return;
        }

        lock (_lock)
        {
            var isSystemPid = pid == 4;
            var conf = isSystemPid ? AttributionConfidence.Low : AttributionConfidence.Medium;
            var src = isSystemPid ? "System (PID 4) — lazy/cached kernel flush" : "Windows Process I/O Counters";
            var bucket = GetOrCreateUnsafe(pid, processName, exePath, utcNow, conf, src);
            bucket.BytesWritten += Math.Max(0, deltaBytes);
            bucket.PendingBytesDelta += Math.Max(0, deltaBytes);
            bucket.WriteOperations += Math.Max(0, deltaOps);
            bucket.PendingOpsDelta += Math.Max(0, deltaOps);
            bucket.LastSeenUtc = utcNow;

            if (!string.IsNullOrWhiteSpace(exePath) && string.IsNullOrWhiteSpace(bucket.ExecutablePath))
            {
                bucket.ExecutablePath = exePath;
            }
        }
    }

    public IReadOnlyList<ProcessActivitySummary> GetTopProcesses(int limit = 100)
    {
        lock (_lock)
        {
            return _buckets.Values
                .OrderByDescending(b => b.BytesWritten)
                .ThenByDescending(b => b.WriteOperations)
                .Take(Math.Clamp(limit, 1, 500))
                .Select(ToSummary)
                .ToList();
        }
    }

    public IReadOnlyList<ProcessActivityHistoryRow> ConsumePendingPersistenceDeltas(DateTimeOffset utcNow)
    {
        var list = new List<ProcessActivityHistoryRow>();
        lock (_lock)
        {
            foreach (var b in _buckets.Values)
            {
                if (b.PendingBytesDelta <= 0 && b.PendingOpsDelta <= 0)
                {
                    continue;
                }

                var primary = b.DirectoryBytes
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => kv.Key)
                    .FirstOrDefault();

                list.Add(new ProcessActivityHistoryRow(
                    0,
                    b.ProcessId,
                    b.ProcessName,
                    b.ExecutablePath,
                    b.PendingBytesDelta,
                    b.PendingOpsDelta,
                    primary,
                    utcNow,
                    b.Confidence,
                    b.AttributionSource));

                b.PendingBytesDelta = 0;
                b.PendingOpsDelta = 0;
            }
        }

        return list;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _buckets.Clear();
        }
    }

    private ProcessBucket GetOrCreateUnsafe(
        int pid,
        string processName,
        string? exePath,
        DateTimeOffset utcNow,
        AttributionConfidence confidence,
        string source)
    {
        if (!_buckets.TryGetValue(pid, out var bucket))
        {
            bucket = new ProcessBucket(pid, string.IsNullOrWhiteSpace(processName) ? $"PID {pid}" : processName, exePath, utcNow, confidence, source);
            _buckets[pid] = bucket;
        }
        else if (!string.IsNullOrWhiteSpace(processName) && bucket.ProcessName.StartsWith("PID ", StringComparison.Ordinal))
        {
            bucket.ProcessName = processName;
        }

        return bucket;
    }

    private static ProcessActivitySummary ToSummary(ProcessBucket b)
    {
        var dirs = b.DirectoryBytes
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => kv.Key)
            .ToList();

        var primary = dirs.Count > 0 ? dirs[0] : null;
        var window = b.LastSeenUtc - b.FirstSeenUtc;
        if (window < TimeSpan.Zero)
        {
            window = TimeSpan.Zero;
        }

        return new ProcessActivitySummary(
            b.ProcessId,
            b.ProcessName,
            b.ExecutablePath,
            b.BytesWritten,
            b.WriteOperations,
            b.DistinctFiles.Count,
            primary,
            dirs,
            b.RecentFiles.AsEnumerable().Reverse().ToList(),
            b.FirstSeenUtc,
            b.LastSeenUtc,
            window,
            b.Confidence,
            b.AttributionSource);
    }

    private sealed class ProcessBucket
    {
        public int ProcessId { get; }
        public string ProcessName { get; set; }
        public string? ExecutablePath { get; set; }
        public long BytesWritten { get; set; }
        public long WriteOperations { get; set; }
        public long PendingBytesDelta { get; set; }
        public long PendingOpsDelta { get; set; }
        public DateTimeOffset FirstSeenUtc { get; }
        public DateTimeOffset LastSeenUtc { get; set; }
        public AttributionConfidence Confidence { get; set; }
        public string AttributionSource { get; set; }
        public HashSet<string> DistinctFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RecentFiles { get; } = new();
        public Dictionary<string, long> DirectoryBytes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ProcessBucket(int pid, string name, string? exePath, DateTimeOffset now, AttributionConfidence confidence, string source)
        {
            ProcessId = pid;
            ProcessName = name;
            ExecutablePath = exePath;
            FirstSeenUtc = now;
            LastSeenUtc = now;
            Confidence = confidence;
            AttributionSource = source;
        }
    }
}
