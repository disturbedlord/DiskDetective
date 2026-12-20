namespace DiskDetective.Core.Enums;

public enum DriveMediaType
{
    Unknown,
    Ssd,
    Hdd,
    Removable,
    Network,
    Optical,
    RamDisk
}

public enum DriveHealth
{
    Healthy,
    Low,
    Critical
}

public enum ScanStatus
{
    Queued,
    Running,
    Paused,
    Completed,
    Cancelled,
    Failed,
    Interrupted
}

public enum AllocatedSizeSource
{
    Exact = 0,
    Estimated = 1,
    Unavailable = 2
}

public enum StorageCategory
{
    Windows,
    ProgramFiles,
    ProgramData,
    Users,
    AppData,
    DevelopmentTools,
    DockerWsl,
    Other
}

public enum EntrySortField
{
    LogicalSize,
    AllocatedSize,
    FileCount,
    Modified,
    Name
}

public enum HardLinkMode
{
    Off,
    WindowsDirectoryOnly,
    All
}

public enum ScanIssueKind
{
    AccessDenied,
    ReparsePointSkipped,
    CloudPlaceholder,
    PathTooLong,
    NotFound,
    IoError,
    Excluded,
    MaxDepthExceeded
}

[Flags]
public enum EntryFlags
{
    None = 0,
    ReparsePointNotTraversed = 1,
    CloudPlaceholder = 2,
    HardLinkDuplicate = 4,
    AccessDenied = 8,
    Excluded = 16,
    EmptyDirectory = 32,
    Incomplete = 64
}

public enum ArtifactOrigin
{
    None = 0,
    RedownloadableCache = 1,
    ReinstallableDependencies = 2,
    RebuildableOutput = 3,
    ContainerVirtualDisk = 4,
    DisposableTemp = 5
}
