using DiskDetective.Core.Enums;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;
using Microsoft.Extensions.Logging;

namespace DiskDetective.Infrastructure.Windows;

public sealed class WindowsDriveDiscoveryService : IDriveDiscoveryService
{
    private readonly DriveMediaTypeDetector _mediaDetector;
    private readonly IScanRepository _repository;
    private readonly ILogger<WindowsDriveDiscoveryService> _logger;

    public WindowsDriveDiscoveryService(
        DriveMediaTypeDetector mediaDetector,
        IScanRepository repository,
        ILogger<WindowsDriveDiscoveryService> logger)
    {
        _mediaDetector = mediaDetector;
        _repository = repository;
        _logger = logger;
    }

    public async Task<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken ct = default)
    {
        IReadOnlyDictionary<string, (DateTimeOffset? LastScannedAt, long? LatestCompletedScanId)> meta;
        try
        {
            meta = await _repository.GetDriveScanMetadataAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load drive scan metadata from database.");
            meta = new Dictionary<string, (DateTimeOffset?, long?)>();
        }

        return await Task.Run(() =>
        {
            var results = new List<DriveSnapshot>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var root = PathUtil.GetDriveRoot(drive.Name);
                    if (string.IsNullOrEmpty(root))
                    {
                        continue;
                    }

                    var isReady = drive.IsReady;
                    var volumeLabel = string.Empty;
                    var fileSystem = string.Empty;
                    long totalBytes = 0;
                    long freeBytes = 0;

                    if (isReady)
                    {
                        try { volumeLabel = drive.VolumeLabel ?? string.Empty; } catch { }
                        try { fileSystem = drive.DriveFormat ?? string.Empty; } catch { }
                        try { totalBytes = drive.TotalSize; } catch { }
                        try { freeBytes = drive.AvailableFreeSpace; } catch { }
                    }

                    var mediaType = isReady
                        ? _mediaDetector.Detect(root, drive.DriveType)
                        : DriveMediaType.Unknown;

                    DateTimeOffset? lastScannedAt = null;
                    long? latestScanId = null;
                    if (meta.TryGetValue(root, out var m))
                    {
                        lastScannedAt = m.LastScannedAt;
                        latestScanId = m.LatestCompletedScanId;
                    }

                    results.Add(new DriveSnapshot(
                        root, volumeLabel, fileSystem, drive.DriveType, mediaType,
                        totalBytes, freeBytes, isReady, lastScannedAt, latestScanId));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Skipped drive {Name} during discovery.", drive.Name);
                }
            }

            return (IReadOnlyList<DriveSnapshot>)results
                .OrderBy(d => d.RootPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct).ConfigureAwait(false);
    }
}
