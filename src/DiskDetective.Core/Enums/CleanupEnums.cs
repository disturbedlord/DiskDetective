namespace DiskDetective.Core.Enums;

/// <summary>
/// Deletion action chosen by the user for a confirmed cleanup batch.
/// </summary>
public enum CleanupAction
{
    RecycleBin = 1,
    PermanentDelete = 2
}

/// <summary>
/// Outcome or eligibility status of a single cleanup item.
/// </summary>
public enum CleanupItemStatus
{
    Eligible = 0,
    Succeeded = 1,
    Blocked = 2,
    InUse = 3,
    NotFound = 4,
    Failed = 5
}
