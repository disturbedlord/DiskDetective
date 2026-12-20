using System.Security;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace DiskDetective.Infrastructure.Windows;

/// <summary>
/// Reads installed Windows application metadata (read-only, no admin required) from
/// HKLM (64-bit &amp; WOW6432Node) and HKCU Uninstall registry keys.
/// </summary>
public sealed class RegistryInstalledAppsProvider : IInstalledAppsProvider
{
    private readonly ILogger<RegistryInstalledAppsProvider> _logger;

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey)[] UninstallRoots =
    [
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
    ];

    public RegistryInstalledAppsProvider(ILogger<RegistryInstalledAppsProvider> logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<InstalledAppRegistration> GetInstalledApps()
    {
        var results = new List<InstalledAppRegistration>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hive, view, subKeyPath) in UninstallRoots)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(subKeyPath, writable: false);
                if (uninstallKey is null) continue;

                foreach (var childName in uninstallKey.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = uninstallKey.OpenSubKey(childName, writable: false);
                        if (appKey is null) continue;

                        if (appKey.GetValue("SystemComponent") is int sysComp && sysComp == 1)
                        {
                            continue;
                        }

                        var displayName = appKey.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            continue;
                        }

                        var trimName = displayName.Trim();
                        var installLoc = appKey.GetValue("InstallLocation") as string;
                        var dedupKey = $"{trimName}|{(installLoc ?? string.Empty).Trim()}";
                        if (!seen.Add(dedupKey))
                        {
                            continue;
                        }

                        results.Add(new InstalledAppRegistration(
                            trimName,
                            appKey.GetValue("Publisher") as string,
                            appKey.GetValue("DisplayVersion") as string,
                            string.IsNullOrWhiteSpace(installLoc) ? null : installLoc.Trim().Trim('"'),
                            appKey.GetValue("UninstallString") as string));
                    }
                    catch (SecurityException) { }
                    catch (IOException) { }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read Uninstall registry hive {Hive} ({View}).", hive, view);
            }
        }

        return results;
    }
}
