using System.Globalization;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IHybridRagSearchService
{
    Task<IReadOnlyList<RagChunkHit>> SearchAsync(
        string query,
        int topK = 6,
        double minScore = 0.01,
        CancellationToken ct = default);
}

public sealed class HybridRagSearchService : IHybridRagSearchService
{
    private const int CandidateLimit = 20;
    private const double RrfConstantK = 60.0;
    private const double MinVectorSimilarity = 0.25;
    private const int MaxTopK = 8;

    private static readonly HashSet<string> VietnameseStopwords = new(StringComparer.Ordinal)
    {
        "va", "cua", "cho", "trong", "la", "co", "khong", "cac", "nhung", "theo",
        "voi", "tu", "den", "ve", "tai", "nay", "do", "duoc", "bi", "da", "se",
        "dang", "de", "khi", "neu", "nhu", "hoac", "ma", "thi", "bang", "tren",
        "duoi", "nao", "gi", "ai", "dau", "hay", "nham", "boi", "vi", "nen",
        "cung", "con", "lai", "ra", "vao", "len", "xuong", "qua", "o"
    };

    private readonly DocumentRagDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IEmbeddingProvider _embeddingProvider;

    public HybridRagSearchService(
        DocumentRagDbContext db,
        ITenantContext tenantContext,
        IEmbeddingProvider embeddingProvider)
    {
        _db = db;
        _tenantContext = tenantContext;
        _embeddingProvider = embeddingProvider;
    }

    public static string BuildPostgresHybridRrfSql()
        => """
           WITH filtered_chunks AS (
               SELECT
                   c.id AS chunk_id,
                   d.id AS document_id,
                   d.file_name,
                   d.title,
                   COALESCE(c.page_number, 1) AS page_number,
                   c.section_title,
                   c.content,
                   c.embedding,
                   COALESCE(
                       c.search_tsv,
                       setweight(to_tsvector('simple', unaccent('unaccent', replace(replace(COALESCE(c.section_title, ''), 'đ', 'd'), 'Đ', 'D'))), 'A') ||
                       setweight(to_tsvector('simple', unaccent('unaccent', replace(replace(COALESCE(c.content, ''), 'đ', 'd'), 'Đ', 'D'))), 'B')
                   ) AS doc_tsv
               FROM document_chunks c
               INNER JOIN documents d ON d.id = c.document_id
               WHERE d.tenant_id = @tenantId
                 AND d.deleted_at IS NULL
                 AND d.is_latest = true
                 AND d.status = 'Ready'
                 AND d.access_level = ANY(@allowedLevels)
           ),
           vec_ranked AS (
               SELECT
                   chunk_id,
                   (1.0 - (embedding <=> CAST(@queryVector AS vector)))::double precision AS vector_score,
                   ROW_NUMBER() OVER (ORDER BY embedding <=> CAST(@queryVector AS vector) ASC) AS rank_vec
               FROM filtered_chunks
               WHERE embedding IS NOT NULL
                 AND (1.0 - (embedding <=> CAST(@queryVector AS vector))) >= 0.25
               ORDER BY embedding <=> CAST(@queryVector AS vector) ASC
               LIMIT 20
           ),
           fts_query AS (
               SELECT NULLIF(
                   replace(
                       plainto_tsquery(
                           'simple',
                           unaccent('unaccent', replace(replace(@query, 'đ', 'd'), 'Đ', 'D'))
                       )::text,
                       ' & ',
                       ' | '
                   ),
                   ''
               )::tsquery AS q
           ),
           fts_ranked AS (
               SELECT
                   fc.chunk_id,
                   ts_rank_cd(fc.doc_tsv, fq.q)::double precision AS keyword_score,
                   ROW_NUMBER() OVER (ORDER BY ts_rank_cd(fc.doc_tsv, fq.q) DESC) AS rank_fts
               FROM filtered_chunks fc
               CROSS JOIN fts_query fq
               WHERE fq.q IS NOT NULL
                 AND fc.doc_tsv @@ fq.q
               ORDER BY keyword_score DESC
               LIMIT 20
           ),
           fused AS (
               SELECT
                   COALESCE(v.chunk_id, f.chunk_id) AS chunk_id,
                   COALESCE(v.vector_score, 0.0)::double precision AS vector_score,
                   COALESCE(f.keyword_score, 0.0)::double precision AS keyword_score,
                   (
                       COALESCE(1.0 / (60.0 + v.rank_vec), 0.0) +
                       COALESCE(1.0 / (60.0 + f.rank_fts), 0.0)
                   )::double precision AS rrf_score
               FROM vec_ranked v
               FULL OUTER JOIN fts_ranked f ON v.chunk_id = f.chunk_id
           )
           SELECT
               fc.document_id AS DocumentId,
               fc.file_name AS FileName,
               fc.title AS Title,
               fc.page_number AS PageNumber,
               fc.section_title AS SectionTitle,
               fc.content AS Excerpt,
               fused.rrf_score AS RrfScore,
               fused.vector_score AS VectorScore,
               fused.keyword_score AS KeywordScore
           FROM fused
           INNER JOIN filtered_chunks fc ON fc.chunk_id = fused.chunk_id
           WHERE fused.rrf_score >= @minScore
           ORDER BY fused.rrf_score DESC, fused.vector_score DESC, fused.keyword_score DESC
           LIMIT @topK;
           """;

    public async Task<IReadOnlyList<RagChunkHit>> SearchAsync(
        string query,
        int topK = 6,
        double minScore = 0.01,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return Array.Empty<RagChunkHit>();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<RagChunkHit>();
        }

        var tenantId = _tenantContext.TenantId.Value;
        var allowedLevels = DocumentAccessLevels.GetAllowedLevelsForRole(_tenantContext.WorkspaceRole);
        if (allowedLevels.Count == 0)
        {
            return Array.Empty<RagChunkHit>();
        }

        var clampedTopK = Math.Clamp(topK, 1, MaxTopK);
        var queryEmbedding = await _embeddingProvider.EmbedAsync(query, ct).ConfigureAwait(false);

        if (_db.Database.IsNpgsql())
        {
            return await SearchPostgresAsync(tenantId, allowedLevels, query, queryEmbedding, clampedTopK, minScore, ct)
                .ConfigureAwait(false);
        }

        return await SearchInMemoryOrSqliteAsync(tenantId, allowedLevels, query, queryEmbedding, clampedTopK, minScore, ct)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RagChunkHit>> SearchPostgresAsync(
        Guid tenantId,
        IReadOnlyList<string> allowedLevels,
        string query,
        float[] queryEmbedding,
        int topK,
        double minScore,
        CancellationToken ct)
    {
        var vectorLiteral = FormatVectorLiteral(queryEmbedding);
        var sql = BuildPostgresHybridRrfSql();

        return await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var connection = _db.Database.GetDbConnection();
            var transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
            var command = new CommandDefinition(
                sql,
                new
                {
                    tenantId,
                    allowedLevels = allowedLevels.ToArray(),
                    queryVector = vectorLiteral,
                    query,
                    minScore,
                    topK
                },
                transaction: transaction,
                cancellationToken: token);

            var rows = await connection.QueryAsync<PostgresHitRow>(command).ConfigureAwait(false);
            return (IReadOnlyList<RagChunkHit>)rows
                .Select(r => new RagChunkHit(
                    r.DocumentId,
                    r.FileName,
                    r.Title,
                    r.PageNumber,
                    r.SectionTitle,
                    r.Excerpt,
                    r.RrfScore,
                    r.VectorScore,
                    r.KeywordScore))
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RagChunkHit>> SearchInMemoryOrSqliteAsync(
        Guid tenantId,
        IReadOnlyList<string> allowedLevels,
        string query,
        float[] queryEmbedding,
        int topK,
        double minScore,
        CancellationToken ct)
    {
        // Pre-filter BEFORE ranking by tenant, deleted_at, is_latest, status, and allowed ACL levels.
        var candidates = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.DocumentChunks
                .AsNoTracking()
                .Where(c => c.TenantId == tenantId &&
                            c.Document != null &&
                            c.Document.TenantId == tenantId &&
                            c.Document.DeletedAt == null &&
                            c.Document.IsLatest &&
                            c.Document.Status == DocumentStatuses.Ready &&
                            allowedLevels.Contains(c.Document.AccessLevel))
                .Select(c => new CandidateChunk(
                    c.Id,
                    c.DocumentId,
                    c.Document!.FileName,
                    c.Document!.Title,
                    c.PageNumber ?? 1,
                    c.SectionTitle,
                    c.Content,
                    c.Embedding == null ? null : c.Embedding.ToArray()))
                .ToListAsync(token),
            ct).ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return Array.Empty<RagChunkHit>();
        }

        var normalizedQuery = VietnameseTextNormalizer.NormalizeForSearch(query);
        var queryTokens = VietnameseTextNormalizer.TokenizeKeywords(query);

        // Top 20 vector similarity
        var vectorTop = candidates
            .Where(c => c.Embedding is { Length: > 0 })
            .Select(c => new
            {
                Chunk = c,
                Score = ComputeCosineSimilarity(queryEmbedding, c.Embedding!)
            })
            .Where(x => x.Score >= MinVectorSimilarity)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Chunk.ChunkId)
            .Take(CandidateLimit)
            .Select((x, idx) => (x.Chunk.ChunkId, Rank: idx + 1, x.Score))
            .ToDictionary(x => x.ChunkId, x => (x.Rank, x.Score));

        // Top 20 Vietnamese FTS/keyword scoring
        var keywordTop = candidates
            .Select(c => new
            {
                Chunk = c,
                Score = ComputeVietnameseKeywordScore(normalizedQuery, queryTokens, c.Title, c.SectionTitle, c.Content)
            })
            .Where(x => x.Score > 0.0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Chunk.ChunkId)
            .Take(CandidateLimit)
            .Select((x, idx) => (x.Chunk.ChunkId, Rank: idx + 1, x.Score))
            .ToDictionary(x => x.ChunkId, x => (x.Rank, x.Score));

        var byId = candidates.ToDictionary(c => c.ChunkId);
        var candidateIds = vectorTop.Keys.Union(keywordTop.Keys);

        var hits = new List<RagChunkHit>();
        foreach (var chunkId in candidateIds)
        {
            var chunk = byId[chunkId];
            var hasVec = vectorTop.TryGetValue(chunkId, out var vec);
            var hasFts = keywordTop.TryGetValue(chunkId, out var fts);

            var rrfScore = (hasVec ? 1.0 / (RrfConstantK + vec.Rank) : 0.0)
                         + (hasFts ? 1.0 / (RrfConstantK + fts.Rank) : 0.0);

            if (rrfScore < minScore)
            {
                continue;
            }

            hits.Add(new RagChunkHit(
                chunk.DocumentId,
                chunk.FileName,
                chunk.Title,
                chunk.PageNumber,
                chunk.SectionTitle,
                chunk.Content,
                rrfScore,
                hasVec ? vec.Score : 0.0,
                hasFts ? fts.Score : 0.0));
        }

        return hits
            .OrderByDescending(h => h.RrfScore)
            .ThenByDescending(h => h.VectorScore)
            .ThenByDescending(h => h.KeywordScore)
            .Take(topK)
            .ToList();
    }

    private static double ComputeCosineSimilarity(float[] a, float[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        if (len == 0)
        {
            return 0.0;
        }

        double dot = 0;
        double normA = 0;
        double normB = 0;
        for (var i = 0; i < len; i++)
        {
            var va = a[i];
            var vb = b[i];
            dot += va * vb;
            normA += va * va;
            normB += vb * vb;
        }

        var denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom > 0 ? dot / denom : 0.0;
    }

    private static double ComputeVietnameseKeywordScore(
        string normalizedQuery,
        IReadOnlyList<string> queryTokens,
        string documentTitle,
        string? sectionTitle,
        string content)
    {
        if (queryTokens.Count == 0)
        {
            return 0.0;
        }

        var filteredTokens = queryTokens
            .Where(t => !VietnameseStopwords.Contains(t))
            .ToList();
        var activeTokens = filteredTokens.Count > 0 ? filteredTokens : queryTokens;

        var titleFreqs = VietnameseTextNormalizer.BuildTermFrequencies($"{documentTitle} {sectionTitle}");
        var contentFreqs = VietnameseTextNormalizer.BuildTermFrequencies(content);

        var matchedDistinct = 0;
        var matchedExactCode = false;
        double tfScore = 0.0;

        foreach (var token in activeTokens)
        {
            titleFreqs.TryGetValue(token, out var titleTf);
            contentFreqs.TryGetValue(token, out var contentTf);

            if (titleTf == 0 && contentTf == 0)
            {
                continue;
            }

            matchedDistinct++;
            var weightedTf = (titleTf * 1.5) + contentTf;
            var isExactCode = token.Contains('-', StringComparison.Ordinal)
                || token.Contains('_', StringComparison.Ordinal)
                || (token.Any(char.IsDigit) && token.Any(char.IsLetter));
            if (isExactCode)
            {
                matchedExactCode = true;
            }

            var exactCodeMultiplier = isExactCode ? 2.0 : 1.0;

            tfScore += (1.0 + Math.Log(weightedTf)) * exactCodeMultiplier;
        }

        if (matchedDistinct == 0)
        {
            return 0.0;
        }

        var coverage = matchedDistinct / (double)activeTokens.Count;
        if (!matchedExactCode && activeTokens.Count >= 3 && (matchedDistinct < 2 || coverage < 0.48))
        {
            return 0.0;
        }

        var score = (coverage * 2.0) + (tfScore / Math.Max(1, activeTokens.Count));

        var normalizedFullText = VietnameseTextNormalizer.NormalizeForSearch($"{documentTitle} {sectionTitle} {content}");
        if (normalizedQuery.Length >= 3 && normalizedFullText.Contains(normalizedQuery, StringComparison.Ordinal))
        {
            score += 1.5;
        }

        return score;
    }

    private static string FormatVectorLiteral(float[] values)
    {
        var parts = values.Select(v => v.ToString("G9", CultureInfo.InvariantCulture));
        return $"[{string.Join(",", parts)}]";
    }

    private sealed record CandidateChunk(
        Guid ChunkId,
        Guid DocumentId,
        string FileName,
        string Title,
        int PageNumber,
        string? SectionTitle,
        string Content,
        float[]? Embedding);

    private sealed class PostgresHitRow
    {
        public Guid DocumentId { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public int PageNumber { get; init; }
        public string? SectionTitle { get; init; }
        public string Excerpt { get; init; } = string.Empty;
        public double RrfScore { get; init; }
        public double VectorScore { get; init; }
        public double KeywordScore { get; init; }
    }
}
