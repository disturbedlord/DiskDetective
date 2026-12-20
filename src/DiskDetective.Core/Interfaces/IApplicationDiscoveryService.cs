using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

/// <summary>
/// Read-only provider for installed Windows application metadata (e.g. Registry Uninstall keys).
/// </summary>
public interface IInstalledAppsProvider
{
    IReadOnlyList<InstalledAppRegistration> GetInstalledApps();
}

/// <summary>
/// In-process service discovering installed apps and dev environments (Docker, WSL, Node.js,
/// .NET, Android Studio, Visual Studio, Ollama, Python) and correlating them with real scan sizes.
/// </summary>
public interface IApplicationDiscoveryService
{
    Task<IReadOnlyList<ApplicationStorageProfile>> DiscoverAsync(long scanSessionId, bool forceRefresh = false, CancellationToken ct = default);
    Task<ApplicationStorageSummary> GetSummaryAsync(long scanSessionId, CancellationToken ct = default);
}
