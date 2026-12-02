using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Persistence;

/// <summary>
/// EF Core DbContext for DocumentRag with fail-closed tenant Global Query Filters,
/// pgvector support on PostgreSQL, and JSON vector conversion on SQLite/InMemory.
/// </summary>
public sealed class DocumentRagDbContext : DbContext
{
    private static readonly ValueConverter<DateTimeOffset, long> SqliteUtcTicksConverter = new(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private static readonly ValueConverter<DateTimeOffset?, long?> SqliteNullableUtcTicksConverter = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

    private static readonly ValueConverter<Vector?, string?> JsonVectorConverter = new(
        value => value == null ? null : JsonSerializer.Serialize(value.ToArray(), (JsonSerializerOptions?)null),
        json => string.IsNullOrWhiteSpace(json)
            ? null
            : new Vector(JsonSerializer.Deserialize<float[]>(json, (JsonSerializerOptions?)null) ?? Array.Empty<float>()));

    private static readonly ValueComparer<Vector?> VectorValueComparer = new(
        (left, right) =>
            (left == null && right == null) ||
            (left != null && right != null && left.ToArray().SequenceEqual(right.ToArray())),
        value => value == null ? 0 : value.ToArray().Length,
        value => value == null ? null : new Vector(value.ToArray()));

    private readonly ITenantContext _tenantContext;

    public DocumentRagDbContext(DbContextOptions<DocumentRagDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
    }

    public Guid? CurrentTenantId => _tenantContext.TenantId;

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Database.CurrentTransaction is not null || !Database.IsRelational())
        {
            return await action(ct).ConfigureAwait(false);
        }

        await using var transaction = await Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await action(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task<T> ExecuteInTenantTransactionAsync<T>(
        Guid tenantId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Database.CurrentTransaction is not null && _tenantContext.TenantId != tenantId)
        {
            throw new InvalidOperationException(
                $"Cannot switch tenant context from '{_tenantContext.TenantId}' to '{tenantId}' while a database transaction is already active.");
        }

        if (_tenantContext is not MutableTenantContext mutable)
        {
            return await ExecuteInTransactionAsync(action, ct).ConfigureAwait(false);
        }

        var prevTenantId = mutable.TenantId;
        var prevUserId = mutable.UserId;
        var prevRole = mutable.WorkspaceRole;
        var prevAdmin = mutable.IsPlatformAdmin;

        mutable.SetContext(tenantId, prevUserId, prevRole, prevAdmin);
        try
        {
            return await ExecuteInTransactionAsync(action, ct).ConfigureAwait(false);
        }
        finally
        {
            mutable.SetContext(prevTenantId, prevUserId, prevRole, prevAdmin);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var isNpgsql = Database.IsNpgsql();
        if (isNpgsql)
        {
            modelBuilder.HasPostgresExtension("vector");
        }

        modelBuilder.Entity<Document>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "documents");
            entity.Property(e => e.VersionGroupId).HasColumnName("version_group_id").IsRequired();
            entity.Property(e => e.VersionNumber).HasColumnName("version_number").IsRequired();
            entity.Property(e => e.IsLatest).HasColumnName("is_latest").IsRequired();
            entity.Property(e => e.Title).HasColumnName("title").HasMaxLength(255).IsRequired();
            entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.MimeType).HasColumnName("mime_type").HasMaxLength(150).IsRequired();
            entity.Property(e => e.FileSizeBytes).HasColumnName("file_size_bytes").IsRequired();
            entity.Property(e => e.Sha256Hash).HasColumnName("sha256_hash").HasMaxLength(64).IsRequired();
            entity.Property(e => e.StorageKey).HasColumnName("storage_key").HasMaxLength(500).IsRequired();
            entity.Property(e => e.DocType).HasColumnName("doc_type").HasMaxLength(50).IsRequired();
            entity.Property(e => e.AccessLevel).HasColumnName("access_level").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ForceVisionOcr).HasColumnName("force_vision_ocr").IsRequired();
            entity.Property(e => e.ErrorMessage).HasColumnName("error_message").HasMaxLength(2000);
            entity.Property(e => e.PageCount).HasColumnName("page_count").IsRequired();
            entity.Property(e => e.ChunkCount).HasColumnName("chunk_count").IsRequired();
            entity.Property(e => e.UploadedBy).HasColumnName("uploaded_by");
            entity.Property(e => e.IndexedAt).HasColumnName("indexed_at");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.VersionGroupId, e.VersionNumber }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.IsLatest, e.DeletedAt });
            entity.HasIndex(e => new { e.TenantId, e.AccessLevel, e.Status });
            entity.HasIndex(e => new { e.TenantId, e.Sha256Hash });
        });

        modelBuilder.Entity<DocumentChunk>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "document_chunks");
            entity.Property(e => e.DocumentId).HasColumnName("document_id").IsRequired();
            entity.Property(e => e.ChunkIndex).HasColumnName("chunk_index").IsRequired();
            entity.Property(e => e.PageNumber).HasColumnName("page_number");
            entity.Property(e => e.SectionTitle).HasColumnName("section_title").HasMaxLength(500);
            entity.Property(e => e.Content).HasColumnName("content").IsRequired();
            entity.Property(e => e.TokenCount).HasColumnName("token_count").IsRequired();
            entity.Property(e => e.AccessLevel).HasColumnName("access_level").HasMaxLength(50).IsRequired();

            var embeddingProp = entity.Property(e => e.Embedding).HasColumnName("embedding");
            if (isNpgsql)
            {
                embeddingProp.HasColumnType("vector(1536)");
            }
            else
            {
                embeddingProp.HasConversion(JsonVectorConverter, VectorValueComparer);
            }

            entity.HasIndex(e => new { e.TenantId, e.DocumentId, e.ChunkIndex }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.AccessLevel });

            entity.HasOne(e => e.Document)
                .WithMany(d => d.Chunks)
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        if (string.Equals(Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTimeOffset))
                    {
                        property.SetValueConverter(SqliteUtcTicksConverter);
                    }
                    else if (property.ClrType == typeof(DateTimeOffset?))
                    {
                        property.SetValueConverter(SqliteNullableUtcTicksConverter);
                    }
                }
            }
        }
    }

    private void ConfigureTenantScopedEntity<TEntity>(EntityTypeBuilder<TEntity> entity, string tableName)
        where TEntity : TenantScopedEntity
    {
        entity.ToTable(tableName);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.TenantId).HasColumnName("tenant_id").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.HasIndex(e => e.TenantId);
        entity.HasQueryFilter(e => CurrentTenantId.HasValue && e.TenantId == CurrentTenantId.GetValueOrDefault());
    }
}
