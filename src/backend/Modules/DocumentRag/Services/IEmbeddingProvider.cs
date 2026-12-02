using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IEmbeddingProvider
{
    public const int Dimensions = 1536;
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);
}

public sealed class DeterministicHashEmbeddingProvider : IEmbeddingProvider
{
    public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var vector = new float[IEmbeddingProvider.Dimensions];
        var inputBytes = Encoding.UTF8.GetBytes(text ?? string.Empty);

        var offset = 0;
        var counter = 0;
        double normSquared = 0;

        while (offset < vector.Length)
        {
            var blockInput = new byte[inputBytes.Length + sizeof(int)];
            Buffer.BlockCopy(inputBytes, 0, blockInput, 0, inputBytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(blockInput.AsSpan(inputBytes.Length), counter++);

            var hash = SHA256.HashData(blockInput);
            for (var i = 0; i + 4 <= hash.Length && offset < vector.Length; i += 4)
            {
                var raw = BinaryPrimitives.ReadInt32LittleEndian(hash.AsSpan(i, 4));
                var val = raw / (float)int.MaxValue;
                vector[offset++] = val;
                normSquared += val * val;
            }
        }

        var norm = (float)Math.Sqrt(normSquared);
        if (norm > 0f)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return Task.FromResult(vector);
    }
}

public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly DeterministicHashEmbeddingProvider _fallback = new();

    public OpenAiCompatibleEmbeddingProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var endpoint = _configuration["Ai:EmbeddingEndpoint"];
        var apiKey = _configuration["Ai:EmbeddingApiKey"];
        var model = _configuration["Ai:EmbeddingModel"] ?? "text-embedding-3-small";

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
        {
            return await _fallback.EmbedAsync(text, ct).ConfigureAwait(false);
        }

        var client = _httpClientFactory.CreateClient("DocumentRagAi");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var payload = new
        {
            model,
            input = text,
            dimensions = IEmbeddingProvider.Dimensions
        };

        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var embeddingArray = doc.RootElement
            .GetProperty("data")[0]
            .GetProperty("embedding");

        var result = new float[embeddingArray.GetArrayLength()];
        var idx = 0;
        foreach (var item in embeddingArray.EnumerateArray())
        {
            result[idx++] = item.GetSingle();
        }

        return result;
    }
}
