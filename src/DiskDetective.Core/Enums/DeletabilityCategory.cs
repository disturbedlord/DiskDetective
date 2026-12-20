namespace DiskDetective.Core.Enums;

/// <summary>
/// Deletability safety classification for files and directories.
/// </summary>
public enum DeletabilityCategory
{
    Unknown = 0,
    SafeToDelete = 1,
    ReviewBeforeDeleting = 2,
    Protected = 3
}

/// <summary>
/// Qualitative confidence level associated with a classification match.
/// </summary>
public enum ConfidenceLevel
{
    Low = 0,
    Medium = 1,
    High = 2
}

/// <summary>
/// Matching strategy used by configurable classification rules.
/// </summary>
public enum ClassificationPatternKind
{
    PathContains = 0,
    FolderNameExact = 1,
    FileExtensionInFolder = 2,
    PathPrefix = 3
}
