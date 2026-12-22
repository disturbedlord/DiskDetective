using DiskDetective.Core.Models;

namespace DiskDetective.Core.Interfaces;

public interface IAiFolderAdvisorService
{
    string BuildSanitizedPrompt(AiFolderAdviceRequest request);
    Task<AiFolderAdviceResult> AnalyzeFolderAsync(AiFolderAdviceRequest request, CancellationToken ct = default);
}
