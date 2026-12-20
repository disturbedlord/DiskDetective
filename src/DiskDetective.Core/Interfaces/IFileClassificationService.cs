using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

/// <summary>
/// In-process service managing rule-based deletability classification and persistence.
/// Read-only in Phase 3: never deletes or modifies scanned user files.
/// </summary>
public interface IFileClassificationService
{
    Task<ClassificationSummary> ClassifyScanAsync(long scanSessionId, bool forceReclassify = false, CancellationToken ct = default);
    Task<ClassificationSummary?> GetSummaryAsync(long scanSessionId, CancellationToken ct = default);
    Task<IReadOnlyList<ClassifiedItemView>> QueryItemsAsync(ClassificationQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<ClassificationRuleDefinition>> GetRulesAsync(CancellationToken ct = default);
    Task SaveCustomRuleAsync(ClassificationRuleDefinition rule, CancellationToken ct = default);
    Task SetRuleEnabledAsync(string ruleId, bool isEnabled, CancellationToken ct = default);
    Task DeleteCustomRuleAsync(string ruleId, CancellationToken ct = default);
    ClassificationResult ClassifySingle(ClassificationContext context, IReadOnlyList<ClassificationRuleDefinition> activeRules);
}
