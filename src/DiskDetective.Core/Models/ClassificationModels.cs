using DiskDetective.Core.Enums;

namespace DiskDetective.Core.Models;

/// <summary>
/// Input context passed to classification rules for a single scanned entry.
/// </summary>
public sealed record ClassificationContext(
    EntryView Entry,
    IReadOnlySet<(long ParentEntryId, string LowerName)>? BuildOutputSiblings,
    DateTime ReferenceUtc);

/// <summary>
/// Result produced by a classification rule.
/// </summary>
public sealed record ClassificationResult(
    DeletabilityCategory Category,
    double Confidence,
    ConfidenceLevel ConfidenceLevel,
    string RuleId,
    string RuleName,
    string Reason,
    string Consequences,
    string RecommendedAction,
    string? SuggestedCommand,
    bool CanDeleteDirectly,
    bool IsStaleBuild,
    int? DaysSinceModified);

/// <summary>
/// Configurable rule definition persisted in SQLite and evaluated by the engine.
/// </summary>
public sealed record ClassificationRuleDefinition(
    string RuleId,
    string Name,
    string Description,
    DeletabilityCategory Category,
    ClassificationPatternKind PatternKind,
    string Pattern,
    string? RequiredParentPathContains,
    int? MinAgeDays,
    bool AppliesToDirectories,
    bool AppliesToFiles,
    bool CanDeleteDirectly,
    double Confidence,
    string Reason,
    string Consequences,
    string RecommendedAction,
    string? SuggestedCommand,
    bool IsBuiltIn,
    bool IsEnabled,
    int Priority);

/// <summary>
/// Persisted classification view displayed in the Cleanup Recommendations UI.
/// </summary>
public sealed record ClassifiedItemView(
    long EntryId,
    long? ParentEntryId,
    string FullPath,
    string Name,
    string? Extension,
    bool IsDirectory,
    long LogicalSize,
    long AllocatedSize,
    long FileCount,
    DateTime? ModifiedUtc,
    DeletabilityCategory Classification,
    double Confidence,
    ConfidenceLevel ConfidenceLevel,
    string RuleId,
    string RuleName,
    string Reason,
    string Consequences,
    string RecommendedAction,
    string? SuggestedCommand,
    bool CanDeleteDirectly,
    bool IsStaleBuild,
    int? DaysSinceModified,
    double PercentOfDrive);

/// <summary>
/// Aggregate byte and item counts per deletability category for a scan session.
/// </summary>
public sealed record ClassificationSummary(
    long ScanSessionId,
    long SafeBytes,
    int SafeCount,
    long ReviewBytes,
    int ReviewCount,
    long ProtectedBytes,
    int ProtectedCount,
    long UnknownBytes,
    int UnknownCount,
    long StaleBuildBytes,
    int StaleBuildCount,
    DateTime? ClassifiedAtUtc)
{
    public long PotentialRecoverableBytes => SafeBytes + ReviewBytes;
}

/// <summary>
/// Filter and pagination options for querying classified items.
/// </summary>
public sealed record ClassificationQuery(
    long ScanSessionId,
    DeletabilityCategory? Category = null,
    bool StaleBuildsOnly = false,
    string? SearchText = null,
    int Limit = 250,
    int Offset = 0);
