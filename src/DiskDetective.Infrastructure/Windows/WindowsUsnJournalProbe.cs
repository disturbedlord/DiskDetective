using System.Runtime.InteropServices;

namespace DiskDetective.Infrastructure.Windows;

public sealed record UsnProbeResult(
    bool IsAvailable,
    ulong JournalId,
    long NextUsn,
    string? LimitationNote);

public static class WindowsUsnJournalProbe
{
    public static UsnProbeResult Probe(string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
        {
            return new UsnProbeResult(false, 0, 0, "Not a local drive volume; using FileSystemWatcher + periodic snapshots.");
        }

        var volumePath = $@"\\.\{char.ToUpperInvariant(driveRoot[0])}:";
        try
        {
            using var handle = NativeMethods.CreateFileW(
                volumePath,
                NativeMethods.GENERIC_READ,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                var note = err == 5
                    ? "Standard user mode: using FileSystemWatcher + periodic snapshots (USN Change Journal requires Administrator)."
                    : $"USN Change Journal unavailable (Win32 error {err}); using FileSystemWatcher + periodic snapshots.";
                return new UsnProbeResult(false, 0, 0, note);
            }

            if (NativeMethods.DeviceIoControl(
                    handle,
                    NativeMethods.FSCTL_QUERY_USN_JOURNAL,
                    IntPtr.Zero,
                    0,
                    out var data,
                    Marshal.SizeOf<NativeMethods.USN_JOURNAL_DATA_V0>(),
                    out _,
                    IntPtr.Zero))
            {
                return new UsnProbeResult(true, data.UsnJournalID, data.NextUsn, null);
            }

            var ioErr = Marshal.GetLastWin32Error();
            return new UsnProbeResult(
                false,
                0,
                0,
                $"USN Change Journal not active on {driveRoot.TrimEnd('\\')} (error {ioErr}); using FileSystemWatcher + periodic snapshots.");
        }
        catch (Exception ex)
        {
            return new UsnProbeResult(false, 0, 0, $"USN probe skipped ({ex.Message}); using FileSystemWatcher + periodic snapshots.");
        }
    }
}
