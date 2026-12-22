namespace DiskDetective.Core.Models;

public enum AiProviderKind
{
    CopyPromptOnly = 0,
    Ollama = 1,
    Gemini = 2,
    OpenAi = 3
}

public sealed record AiFolderAdviceRequest(
    string FullPath,
    string Name,
    bool IsDirectory,
    long AllocatedBytes,
    long FileCount,
    DateTime? ModifiedUtc,
    IReadOnlyList<string> TopChildSamples,
    string? BuiltInClassification = null,
    string? BuiltInRuleName = null,
    string? BuiltInReason = null);

public sealed record AiFolderAdviceResult(
    bool Succeeded,
    int ReclaimableScore,
    string Verdict,
    string Summary,
    string Risks,
    string RecommendedAction,
    string? SuggestedCommand,
    string SanitizedPrompt,
    string ProviderLabel,
    string? ErrorMessage = null);
