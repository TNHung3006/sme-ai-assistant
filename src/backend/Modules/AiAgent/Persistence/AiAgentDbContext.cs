using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Persistence;

/// <summary>
/// EF Core DbContext for AiAgent with fail-closed tenant Global Query Filters and transaction helpers.
/// </summary>
public sealed class AiAgentDbContext : DbContext
{
    private static readonly ValueConverter<DateTimeOffset, long> SqliteUtcTicksConverter = new(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private static readonly ValueConverter<DateTimeOffset?, long?> SqliteNullableUtcTicksConverter = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

    private readonly ITenantContext _tenantContext;

    public AiAgentDbContext(DbContextOptions<AiAgentDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
    }

    public Guid? CurrentTenantId => _tenantContext.TenantId;
    public Guid? CurrentUserId => _tenantContext.UserId;

    public DbSet<AiQueryLog> AiQueryLogs => Set<AiQueryLog>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<AiUsageLog> AiUsageLogs => Set<AiUsageLog>();
    public DbSet<TenantQuotaAlert> TenantQuotaAlerts => Set<TenantQuotaAlert>();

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

        modelBuilder.Entity<AiQueryLog>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "ai_query_logs");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.WorkspaceRole).HasColumnName("workspace_role").HasMaxLength(50).IsRequired();
            entity.Property(e => e.DbRole).HasColumnName("db_role").HasMaxLength(50).IsRequired();
            entity.Property(e => e.NaturalQuestion).HasColumnName("natural_question").IsRequired();
            entity.Property(e => e.GeneratedSql).HasColumnName("generated_sql").IsRequired();
            entity.Property(e => e.ExecutedSql).HasColumnName("executed_sql");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ErrorMessage).HasColumnName("error_message").HasMaxLength(2000);
            entity.Property(e => e.RowCount).HasColumnName("row_count").IsRequired();
            entity.Property(e => e.LatencyMs).HasColumnName("latency_ms").IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.CreatedAt });
            entity.HasIndex(e => new { e.TenantId, e.Status });
            entity.HasIndex(e => new { e.TenantId, e.UserId });
        });

        modelBuilder.Entity<ChatSession>(entity =>
        {
            entity.ToTable("chat_sessions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
            entity.Property(e => e.UserId).HasColumnName("user_id").IsRequired();
            entity.Property(e => e.Title).HasColumnName("title").HasMaxLength(255).IsRequired();
            entity.Property(e => e.LastMessageAt).HasColumnName("last_message_at").IsRequired();

            entity.HasIndex(e => e.TenantId);
            entity.HasIndex(e => new { e.TenantId, e.UserId, e.LastMessageAt });
            entity.HasQueryFilter(e =>
                CurrentTenantId.HasValue &&
                e.TenantId == CurrentTenantId.GetValueOrDefault() &&
                CurrentUserId.HasValue &&
                e.UserId == CurrentUserId.GetValueOrDefault());
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.ToTable("chat_messages");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
            entity.Property(e => e.SessionId).HasColumnName("session_id").IsRequired();
            entity.Property(e => e.Role).HasColumnName("role").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Content).HasColumnName("content").IsRequired();
            entity.Property(e => e.CitationsJson).HasColumnName("citations_json");
            entity.Property(e => e.TableAndSqlJson).HasColumnName("table_and_sql_json");
            entity.Property(e => e.ChartSpecJson).HasColumnName("chart_spec_json");
            entity.Property(e => e.ProposalJson).HasColumnName("proposal_json");
            entity.Property(e => e.ToolCallsCount).HasColumnName("tool_calls_count").IsRequired();

            entity.HasIndex(e => e.TenantId);
            entity.HasIndex(e => new { e.TenantId, e.SessionId, e.CreatedAt });

            entity.HasOne(e => e.Session)
                .WithMany(s => s.Messages)
                .HasForeignKey(e => e.SessionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e =>
                CurrentTenantId.HasValue &&
                e.TenantId == CurrentTenantId.GetValueOrDefault() &&
                CurrentUserId.HasValue &&
                e.Session != null &&
                e.Session.UserId == CurrentUserId.GetValueOrDefault());
        });

        modelBuilder.Entity<AiUsageLog>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "ai_usage_logs");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.OperationType).HasColumnName("operation_type").HasMaxLength(60).IsRequired();
            entity.Property(e => e.ModelName).HasColumnName("model_name").HasMaxLength(100).IsRequired();
            entity.Property(e => e.PromptTokens).HasColumnName("prompt_tokens").IsRequired();
            entity.Property(e => e.CompletionTokens).HasColumnName("completion_tokens").IsRequired();
            entity.Property(e => e.EmbeddingTokens).HasColumnName("embedding_tokens").IsRequired();
            entity.Property(e => e.TotalTokens).HasColumnName("total_tokens").IsRequired();
            entity.Property(e => e.EstimatedCostUsd).HasColumnName("estimated_cost_usd").HasPrecision(18, 6).IsRequired();
            entity.Property(e => e.UsageMonth).HasColumnName("usage_month").HasMaxLength(7).IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.UsageMonth });
            entity.HasIndex(e => new { e.TenantId, e.UsageMonth, e.OperationType });
        });

        modelBuilder.Entity<TenantQuotaAlert>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "tenant_quota_alerts");
            entity.Property(e => e.UsageMonth).HasColumnName("usage_month").HasMaxLength(7).IsRequired();
            entity.Property(e => e.ThresholdPercent).HasColumnName("threshold_percent").IsRequired();
            entity.Property(e => e.UsedTokensAtTrigger).HasColumnName("used_tokens_at_trigger").IsRequired();
            entity.Property(e => e.MonthlyQuotaAtTrigger).HasColumnName("monthly_quota_at_trigger").IsRequired();
            entity.Property(e => e.NotifiedAt).HasColumnName("notified_at").IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.UsageMonth, e.ThresholdPercent }).IsUnique();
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
