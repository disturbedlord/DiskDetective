using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

/// <summary>
/// Extensible classification rule evaluated against a scanned filesystem entry.
/// </summary>
public interface IClassificationRule
{
    string RuleId { get; }
    int Priority { get; }
    ClassificationRuleDefinition Definition { get; }
    ClassificationResult? Evaluate(ClassificationContext context);
}
