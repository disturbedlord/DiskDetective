using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Infrastructure.Windows;

public sealed class WindowsFileAllocationInfo : IFileAllocationInfo
{
    private readonly ConcurrentDictionary<string, long> _clusterSizeCache = new(StringComparer.OrdinalIgnoreCase);

    public long GetClusterSize(string rootPath)
    {
        var root = PathUtil.GetDriveRoot(rootPath);
        if (string.IsNullOrEmpty(root))
        {
            return 0;
        }

        return _clusterSizeCache.GetOrAdd(root, static r =>
        {
            try
            {
                if (NativeMethods.GetDiskFreeSpaceW(r, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
                {
                    return (long)sectorsPerCluster * bytesPerSector;
                }
            }
            catch
            {
                // Fall back to 0 (unavailable).
            }

            return 0;
        });
    }

    public bool TryGetCompressedSize(string path, out long size)
    {
        size = 0;
        try
        {
            var extPath = NativeMethods.ToExtendedPath(path);
            var low = NativeMethods.GetCompressedFileSizeW(extPath, out var high);
            if (low == NativeMethods.INVALID_FILE_SIZE)
            {
                var err = Marshal.GetLastWin32Error();
                if (err != 0)
                {
                    return false;
                }
            }

            size = ((long)high << 32) | low;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetFileIdentity(string path, out FileIdentity id, out int linkCount)
    {
        id = default;
        linkCount = 1;

        try
        {
            var extPath = NativeMethods.ToExtendedPath(path);
            using var handle = NativeMethods.CreateFileW(
                extPath,
                NativeMethods.FILE_READ_ATTRIBUTES,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return false;
            }

            if (!NativeMethods.GetFileInformationByHandle(handle, out var info))
            {
                return false;
            }

            var fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            id = new FileIdentity(info.VolumeSerialNumber, fileIndex);
            linkCount = (int)info.NumberOfLinks;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
