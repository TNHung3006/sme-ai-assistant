using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IVisionPageExtractor
{
    bool IsConfigured => true;
    Task<string> ExtractPageTextAsync(byte[] pdfBytes, int pageNumber, Guid tenantId, CancellationToken ct = default);
}

public sealed class VisionModelPageExtractor : IVisionPageExtractor
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public VisionModelPageExtractor(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_configuration["Ai:VisionEndpoint"]) &&
        !string.IsNullOrWhiteSpace(_configuration["Ai:VisionApiKey"]);

    public async Task<string> ExtractPageTextAsync(byte[] pdfBytes, int pageNumber, Guid tenantId, CancellationToken ct = default)
    {
        var endpoint = _configuration["Ai:VisionEndpoint"];
        var apiKey = _configuration["Ai:VisionApiKey"];
        var model = _configuration["Ai:VisionModel"] ?? "gpt-4o-mini";

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
        {
            return string.Empty;
        }

        var client = _httpClientFactory.CreateClient("DocumentRagAi");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var base64Payload = Convert.ToBase64String(pdfBytes);
        var payload = new
        {
            model,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            text = $"Extract all readable text and Markdown tables from PDF page {pageNumber} (tenant {tenantId:D})."
                        },
                        new
                        {
                            type = "file",
                            file = new
                            {
                                filename = $"document-page-{pageNumber}.pdf",
                                file_data = $"data:application/pdf;base64,{base64Payload}"
                            }
                        }
                    }
                }
            },
            temperature = 0
        };

        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var content = choices[0].GetProperty("message").GetProperty("content").GetString();
            return content ?? string.Empty;
        }

        return string.Empty;
    }
}
