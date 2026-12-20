using DiskDetective.Core.Models;

namespace DiskDetective.Core.Services;

public static class DiskAlertEvaluator
{
    private const long BytesPerMiB = 1024L * 1024L;
    private const long BytesPerGiB = 1024L * 1024L * 1024L;

    public static IReadOnlyList<DiskAlertRecord> Evaluate(
        AppSettings settings,
        StorageSnapshotRecord snapshot,
        GrowthRateSummary? growthRate,
        IReadOnlyList<FolderGrowthStat> topGrowingFolders,
        DateTimeOffset now)
    {
        var alerts = new List<DiskAlertRecord>();
        var driveLabel = snapshot.DriveRoot.TrimEnd('\\');

        if (settings.LowSpaceThresholdGb > 0 && snapshot.TotalBytes > 0)
        {
            var thresholdBytes = (long)(settings.LowSpaceThresholdGb * BytesPerGiB);
            if (snapshot.FreeBytes < thresholdBytes)
            {
                alerts.Add(new DiskAlertRecord(
                    0,
                    snapshot.DriveRoot,
                    DiskAlertKind.LowFreeSpace,
                    AlertSeverity.Critical,
                    $"{driveLabel} low free space",
                    $"{driveLabel} has only {PathUtil.FormatBytes(snapshot.FreeBytes)} remaining (below {settings.LowSpaceThresholdGb:0.#} GB threshold).",
                    snapshot.DriveRoot,
                    now,
                    IsAcknowledged: false));
            }
        }

        if (settings.HighUsageThresholdPercent > 0 && snapshot.TotalBytes > 0)
        {
            var usedPct = snapshot.UsedPercent;
            if (usedPct >= settings.HighUsageThresholdPercent)
            {
                var severity = usedPct >= 95.0 ? AlertSeverity.Critical : AlertSeverity.Warning;
                alerts.Add(new DiskAlertRecord(
                    0,
                    snapshot.DriveRoot,
                    DiskAlertKind.HighUsagePercent,
                    severity,
                    $"{driveLabel} usage exceeds {settings.HighUsageThresholdPercent:0.#}%",
                    $"{driveLabel} is {usedPct:0.0}% full ({PathUtil.FormatBytes(snapshot.FreeBytes)} free of {PathUtil.FormatBytes(snapshot.TotalBytes)}).",
                    snapshot.DriveRoot,
                    now,
                    IsAcknowledged: false));
            }
        }

        if (settings.HourlyGrowthAlertGb > 0 && growthRate?.GrowthLastHourBytes is { } hourlyBytes)
        {
            var thresholdBytes = (long)(settings.HourlyGrowthAlertGb * BytesPerGiB);
            if (hourlyBytes >= thresholdBytes)
            {
                alerts.Add(new DiskAlertRecord(
                    0,
                    snapshot.DriveRoot,
                    DiskAlertKind.RapidHourlyGrowth,
                    AlertSeverity.Warning,
                    $"{driveLabel} rapid hourly growth",
                    $"{driveLabel} grew by +{PathUtil.FormatBytes(hourlyBytes)} in the last hour (threshold: {settings.HourlyGrowthAlertGb:0.#} GB/hr).",
                    snapshot.DriveRoot,
                    now,
                    IsAcknowledged: false));
            }
        }

        if (settings.RapidDirectoryGrowthAlertMb > 0 && topGrowingFolders.Count > 0)
        {
            var thresholdBytes = (long)(settings.RapidDirectoryGrowthAlertMb * BytesPerMiB);
            foreach (var folder in topGrowingFolders)
            {
                if (folder.NetBytesAdded >= thresholdBytes)
                {
                    alerts.Add(new DiskAlertRecord(
                        0,
                        snapshot.DriveRoot,
                        DiskAlertKind.RapidDirectoryGrowth,
                        AlertSeverity.Warning,
                        $"Rapid folder growth: {folder.Name}",
                        $"{folder.DirectoryPath} grew by +{PathUtil.FormatBytes(folder.NetBytesAdded)} ({folder.EventCount:N0} events) — threshold {settings.RapidDirectoryGrowthAlertMb:0.#} MB.",
                        folder.DirectoryPath,
                        now,
                        IsAcknowledged: false));
                }
            }
        }

        return alerts;
    }
}
