using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DiskDetective.Core.Enums;
using DiskDetective.Core.Services;

namespace DiskDetective.Infrastructure.Windows;

public sealed class DriveMediaTypeDetector
{
    private readonly ConcurrentDictionary<string, DriveMediaType> _cache = new(StringComparer.OrdinalIgnoreCase);

    public DriveMediaType Detect(string rootPath, DriveType driveType)
    {
        return driveType switch
        {
            DriveType.Removable => DriveMediaType.Removable,
            DriveType.Network => DriveMediaType.Network,
            DriveType.CDRom => DriveMediaType.Optical,
            DriveType.Ram => DriveMediaType.RamDisk,
            DriveType.Fixed => DetectFixedDrive(rootPath),
            _ => DriveMediaType.Unknown
        };
    }

    private DriveMediaType DetectFixedDrive(string rootPath)
    {
        var root = PathUtil.GetDriveRoot(rootPath);
        if (string.IsNullOrEmpty(root))
        {
            return DriveMediaType.Unknown;
        }

        return _cache.GetOrAdd(root, static r =>
        {
            try
            {
                var devicePath = $@"\\.\{r[..2]}";
                using var handle = NativeMethods.CreateFileW(
                    devicePath,
                    dwDesiredAccess: 0, // Query metadata without admin rights.
                    NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    NativeMethods.OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    return DriveMediaType.Unknown;
                }

                var query = new NativeMethods.STORAGE_PROPERTY_QUERY
                {
                    PropertyId = NativeMethods.StorageDeviceSeekPenaltyProperty,
                    QueryType = NativeMethods.PropertyStandardQuery,
                    AdditionalParameters = 0
                };

                var ok = NativeMethods.DeviceIoControl(
                    handle,
                    NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY,
                    ref query,
                    Marshal.SizeOf<NativeMethods.STORAGE_PROPERTY_QUERY>(),
                    out var descriptor,
                    Marshal.SizeOf<NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
                    out _,
                    IntPtr.Zero);

                if (!ok)
                {
                    return DriveMediaType.Unknown;
                }

                return descriptor.IncursSeekPenalty != 0 ? DriveMediaType.Hdd : DriveMediaType.Ssd;
            }
            catch
            {
                return DriveMediaType.Unknown;
            }
        });
    }
}
