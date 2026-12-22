using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.Infrastructure.Services;

public sealed class AiFolderAdvisorService : IAiFolderAdvisorService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly ISettingsService _settingsService;

    public AiFolderAdvisorService(ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public string BuildSanitizedPrompt(AiFolderAdviceRequest request)
    {
        var safePath = AnonymizePath(request.FullPath);
        var safeName = AnonymizePath(request.Name);
        var ageText = request.ModifiedUtc.HasValue
            ? $"{Math.Max(0, (int)(DateTime.UtcNow - request.ModifiedUtc.Value).TotalDays)} days ago"
            : "unknown";
        var children = request.TopChildSamples.Count > 0
            ? string.Join(", ", request.TopChildSamples.Take(10).Select(AnonymizePath))
            : "(none listed)";

        var ruleLine = !string.IsNullOrWhiteSpace(request.BuiltInClassification)
            ? $"\n- PruneBox built-in classification: {request.BuiltInClassification}" +
              (!string.IsNullOrWhiteSpace(request.BuiltInRuleName) ? $" (Rule: {request.BuiltInRuleName})" : "") +
              (!string.IsNullOrWhiteSpace(request.BuiltInReason) ? $" — {request.BuiltInReason}" : "")
            : string.Empty;

        return $$"""
            You are a Windows developer storage advisor inside PruneBox.
            Analyze ONLY the metadata below (no file contents are provided) and reply with valid JSON matching this exact schema:
            {"reclaimableScore": 0-100, "verdict": "Safe"|"Review"|"Keep", "summary": "1-2 sentences on what this folder is", "risks": "1-2 sentences on what breaks if deleted", "recommendedAction": "1 sentence on what to do", "suggestedCommand": "optional CLI command or null"}

            Metadata:
            - Path: {{safePath}}
            - Name: {{safeName}}
            - Type: {{(request.IsDirectory ? "Directory" : "File")}}
            - Size on disk: {{PathUtil.FormatBytes(request.AllocatedBytes)}}
            - File count: {{request.FileCount:N0}}
            - Last modified: {{ageText}}
            - Sample child entries: {{children}}{{ruleLine}}

            Scoring rubric:
            - 80-100 ("Safe"): Standard disposable temp folders and package/build caches (e.g. AppData\Local\Temp, Windows\Temp, npm-cache, pip\cache, uv\cache, .nuget\packages, .cargo\registry, .gradle\caches, go-build, .next, .vite, __pycache__, browser/IDE caches). Note: files currently locked by running apps are safely skipped during cleanup, so being an active Temp or cache folder does NOT make it risky.
            - 40-79 ("Review"): Rebuildable project outputs/dependencies (node_modules, bin/obj, target, .venv, stale installers, AI model caches, or Docker/WSL2 .vhdx which should be compacted rather than deleted).
            - 0-39 ("Keep"): Windows OS core directories (Windows\System32, WinSxS), user documents/media/source code, active databases, credentials, or genuinely unknown folders with unclear purpose.
            Return ONLY raw JSON.
            """;
    }

    public async Task<AiFolderAdviceResult> AnalyzeFolderAsync(AiFolderAdviceRequest request, CancellationToken ct = default)
    {
        var settings = _settingsService.Current;
        var prompt = BuildSanitizedPrompt(request);

        if (settings.AiProvider == AiProviderKind.CopyPromptOnly)
        {
            return new AiFolderAdviceResult(
                Succeeded: false,
                ReclaimableScore: 0,
                Verdict: "Manual",
                Summary: "AI provider is set to Copy Prompt Only. Click 'Copy Prompt' below to paste into ChatGPT, Gemini, or Claude, or configure Ollama / an API key in Settings.",
                Risks: "No data was sent externally.",
                RecommendedAction: "Copy the sanitized prompt or configure Ollama / Gemini / OpenAI in Settings → AI Assistant.",
                SuggestedCommand: null,
                SanitizedPrompt: prompt,
                ProviderLabel: "Copy Prompt Only");
        }

        try
        {
            string rawText;
            string providerLabel;

            switch (settings.AiProvider)
            {
                case AiProviderKind.Ollama:
                    providerLabel = $"Ollama ({settings.AiModel})";
                    rawText = await CallOllamaAsync(settings.OllamaEndpoint, settings.AiModel, prompt, ct).ConfigureAwait(false);
                    break;

                case AiProviderKind.Gemini:
                    if (string.IsNullOrWhiteSpace(settings.AiApiKey))
                    {
                        return ErrorResult(prompt, "Gemini", "Gemini API key is not configured. Add it in Settings → AI Assistant.");
                    }
                    providerLabel = $"Gemini ({settings.AiModel})";
                    rawText = await CallGeminiAsync(settings.AiApiKey.Trim(), settings.AiModel, prompt, ct).ConfigureAwait(false);
                    break;

                case AiProviderKind.OpenAi:
                    if (string.IsNullOrWhiteSpace(settings.AiApiKey))
                    {
                        return ErrorResult(prompt, "OpenAI", "OpenAI API key is not configured. Add it in Settings → AI Assistant.");
                    }
                    providerLabel = $"OpenAI ({settings.AiModel})";
                    rawText = await CallOpenAiAsync(settings.AiApiKey.Trim(), settings.AiModel, prompt, ct).ConfigureAwait(false);
                    break;

                default:
                    return ErrorResult(prompt, "AI", "Unsupported AI provider.");
            }

            return ParseStructuredResponse(rawText, prompt, providerLabel);
        }
        catch (Exception ex)
        {
            return ErrorResult(prompt, settings.AiProvider.ToString(), ex.Message);
        }
    }

    private static async Task<string> CallOllamaAsync(string endpoint, string model, string prompt, CancellationToken ct)
    {
        var baseUrl = string.IsNullOrWhiteSpace(endpoint) ? "http://localhost:11434" : endpoint.TrimEnd('/');
        var modelName = string.IsNullOrWhiteSpace(model) ? "llama3.2" : model.Trim();
        var payload = JsonSerializer.Serialize(new { model = modelName, prompt, stream = false, format = "json" });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{baseUrl}/api/generate", content, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Ollama error ({(int)resp.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("response", out var r) ? r.GetString() ?? string.Empty : body;
    }

    private static async Task<string> CallGeminiAsync(string apiKey, string model, string prompt, CancellationToken ct)
    {
        var modelName = string.IsNullOrWhiteSpace(model) ? "gemini-2.0-flash" : model.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelName)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var payload = JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = prompt } } } },
            generationConfig = new { responseMimeType = "application/json", temperature = 0.2 }
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(url, content, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Gemini API error ({(int)resp.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;
    }

    private static async Task<string> CallOpenAiAsync(string apiKey, string model, string prompt, CancellationToken ct)
    {
        var modelName = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        var payload = JsonSerializer.Serialize(new
        {
            model = modelName,
            response_format = new { type = "json_object" },
            messages = new[] { new { role = "user", content = prompt } }
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenAI API error ({(int)resp.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    private static AiFolderAdviceResult ParseStructuredResponse(string rawText, string prompt, string providerLabel)
    {
        var cleaned = rawText.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var firstBrace = cleaned.IndexOf('{');
            var lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                cleaned = cleaned[firstBrace..(lastBrace + 1)];
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            var score = root.TryGetProperty("reclaimableScore", out var sc) && sc.TryGetInt32(out var sVal)
                ? Math.Clamp(sVal, 0, 100)
                : 0;
            var verdict = root.TryGetProperty("verdict", out var v) ? v.GetString() ?? "Review" : "Review";
            var summary = root.TryGetProperty("summary", out var sm) ? sm.GetString() ?? cleaned : cleaned;
            var risks = root.TryGetProperty("risks", out var rk) ? rk.GetString() ?? "Review carefully before deleting." : "Review carefully before deleting.";
            var action = root.TryGetProperty("recommendedAction", out var ra) ? ra.GetString() ?? "Inspect before cleanup." : "Inspect before cleanup.";
            var cmd = root.TryGetProperty("suggestedCommand", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String
                ? cmdEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(cmd) || cmd.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                cmd = null;
            }

            return new AiFolderAdviceResult(true, score, verdict, summary, risks, action, cmd, prompt, providerLabel);
        }
        catch
        {
            return new AiFolderAdviceResult(true, 0, "Review", cleaned, "Could not parse structured score; review response carefully.", "Inspect before deleting.", null, prompt, providerLabel);
        }
    }

    private static AiFolderAdviceResult ErrorResult(string prompt, string provider, string message) =>
        new(false, 0, "Error", string.Empty, string.Empty, "Check your AI Assistant configuration in Settings or use Copy Prompt.", null, prompt, provider, message);

    public static string AnonymizePath(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var result = input;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            result = result.Replace(userProfile, @"C:\Users\<USER>", StringComparison.OrdinalIgnoreCase);
        }

        var userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
        {
            result = result.Replace($@"\{userName}\", @"\<USER>\", StringComparison.OrdinalIgnoreCase);
            if (result.EndsWith($@"\{userName}", StringComparison.OrdinalIgnoreCase))
            {
                result = result[..^userName.Length] + "<USER>";
            }
        }

        var machineName = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 2)
        {
            result = result.Replace(machineName, "<PC>", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }
}
