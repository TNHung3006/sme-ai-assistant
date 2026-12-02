using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.DocumentRag.Jobs;

namespace SmeAssistant.Modules.DocumentRag.Services;

public static class DocumentRagServiceCollectionExtensions
{
    public static IServiceCollection AddDocumentRagModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient("DocumentRagAi");

        var storageProvider = configuration["DocumentStorage:Provider"];
        var minioEndpoint = configuration["DocumentStorage:Endpoint"] ?? configuration["Minio:Endpoint"];
        var useMinio = string.Equals(storageProvider, "Minio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(storageProvider, "S3", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(storageProvider) && !string.IsNullOrWhiteSpace(minioEndpoint));

        if (useMinio)
        {
            services.AddSingleton<IDocumentStorage, MinioDocumentStorage>();
        }
        else
        {
            services.AddSingleton<IDocumentStorage, LocalFileDocumentStorage>();
        }

        services.AddScoped<IVisionPageExtractor, VisionModelPageExtractor>();
        services.AddScoped<IDocumentParser, CompositeDocumentParser>();
        services.AddSingleton<IStructureAwareChunker, StructureAwareChunker>();

        var embeddingEndpoint = configuration["Ai:EmbeddingEndpoint"];
        var embeddingApiKey = configuration["Ai:EmbeddingApiKey"];
        if (!string.IsNullOrWhiteSpace(embeddingEndpoint) && !string.IsNullOrWhiteSpace(embeddingApiKey))
        {
            services.AddScoped<IEmbeddingProvider, OpenAiCompatibleEmbeddingProvider>();
        }
        else
        {
            services.AddSingleton<IEmbeddingProvider, DeterministicHashEmbeddingProvider>();
        }

        services.AddScoped<IDocumentService, DocumentService>();
        services.AddScoped<IHybridRagSearchService, HybridRagSearchService>();
        services.AddScoped<ICitationRedactionService, CitationRedactionService>();
        services.AddScoped<IContractMetadataExtractor, ContractMetadataExtractor>();
        services.AddScoped<IndexDocumentJob>();

        return services;
    }
}
