namespace Hermes.Infrastructure.Services;

using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

public class OpenRouterClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenRouterClient> _logger;

    public OpenRouterClient(HttpClient httpClient, ILogger<OpenRouterClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<string> SummarizeResultsAsync(
        string rawJson,
        string apiKey,
        string? model = null,
        CancellationToken ct = default)
    {
        var modelName = model ?? "openai/gpt-4o";

        var requestBody = new
        {
            model = modelName,
            messages = new[]
            {
                new
                {
                    role = "system",
                    content = "You are a concise research summarizer. Extract the 3-5 most important insights from the provided search results. Format as bullet points. Keep the total under 300 words."
                },
                new
                {
                    role = "user",
                    content = $"Summarize these search results:\n\n{rawJson}"
                }
            },
            max_tokens = 600,
            temperature = 0.3
        };

        var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(requestBody),
                Encoding.UTF8,
                "application/json")
        };

        request.Headers.Add("Authorization", $"Bearer {apiKey}");
        request.Headers.Add("HTTP-Referer", "https://hermes-orchestrator.local");
        request.Headers.Add("X-Title", "HermesOrchestrator");

        var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);

        try
        {
            var summary = result.GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            return summary ?? "No summary generated.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse OpenRouter response");
            return "Summary generation failed.";
        }
    }
}
