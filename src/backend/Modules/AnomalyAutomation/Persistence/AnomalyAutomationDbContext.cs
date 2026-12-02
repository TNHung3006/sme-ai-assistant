using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Persistence;

/// <summary>
/// EF Core DbContext for AnomalyAutomation with fail-closed Global Query Filters,
/// transaction scoping helpers, and strict append-only immutability on <see cref="AuditLog"/>.
/// </summary>
public sealed class AnomalyAutomationDbContext : DbContext
{
    private static readonly ValueConverter<DateTimeOffset, long> SqliteUtcTicksConverter = new(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private static readonly ValueConverter<DateTimeOffset?, long?> SqliteNullableUtcTicksConverter = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

    private readonly ITenantContext _tenantContext;

    public AnomalyAutomationDbContext(DbContextOptions<AnomalyAutomationDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
    }

    public Guid? CurrentTenantId => _tenantContext.TenantId;
    public bool IsPlatformAdmin => _tenantContext.IsPlatformAdmin;

    public DbSet<ActionProposal> ActionProposals => Set<ActionProposal>();
    public DbSet<ActionExecutionReceipt> ActionExecutionReceipts => Set<ActionExecutionReceipt>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Anomaly> Anomalies => Set<Anomaly>();
    public DbSet<TenantAlertRule> TenantAlertRules => Set<TenantAlertRule>();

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

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceAuditLogImmutability();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceAuditLogImmutability();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void EnforceAuditLogImmutability()
    {
        foreach (var entry in ChangeTracker.Entries<AuditLog>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new InvalidOperationException("AuditLog entries are immutable and cannot be updated or deleted.");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ActionProposal>(entity =>
        {
            ConfigureStrictTenantScopedEntity(entity, "action_proposals");
            entity.Property(e => e.ActionType).HasColumnName("action_type").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Title).HasColumnName("title").HasMaxLength(255).IsRequired();
            entity.Property(e => e.Summary).HasColumnName("summary").HasMaxLength(2000).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnName("payload_json").IsRequired();
            entity.Property(e => e.Source).HasColumnName("source").HasMaxLength(50).IsRequired();
            entity.Property(e => e.SourceReferenceId).HasColumnName("source_reference_id");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").IsRequired();
            entity.Property(e => e.RequestedByUserId).HasColumnName("requested_by_user_id");
            entity.Property(e => e.ApprovedByUserId).HasColumnName("approved_by");
            entity.Property(e => e.ApprovedByRole).HasColumnName("approved_by_role").HasMaxLength(50);
            entity.Property(e => e.ApprovedAt).HasColumnName("approved_at");
            entity.Property(e => e.RejectedByUserId).HasColumnName("rejected_by");
            entity.Property(e => e.RejectedAt).HasColumnName("rejected_at");
            entity.Property(e => e.RejectionReason).HasColumnName("rejection_reason").HasMaxLength(1000);
            entity.Property(e => e.ExecutedAt).HasColumnName("executed_at");
            entity.Property(e => e.ExecutionIdempotencyKey).HasColumnName("execution_idempotency_key").HasMaxLength(120).IsRequired();
            entity.Property(e => e.ExecutionResultJson).HasColumnName("execution_result_json");
            entity.Property(e => e.FailureReason).HasColumnName("failure_reason").HasMaxLength(2000);
            entity.Property(e => e.HangfireJobId).HasColumnName("hangfire_job_id").HasMaxLength(100);
            entity.Property(e => e.RetryCount).HasColumnName("retry_count").IsRequired();
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.Status, e.ExpiresAt });
            entity.HasIndex(e => new { e.TenantId, e.CreatedAt });
            entity.HasIndex(e => new { e.TenantId, e.ExecutionIdempotencyKey }).IsUnique();
        });

        modelBuilder.Entity<ActionExecutionReceipt>(entity =>
        {
            ConfigureStrictTenantScopedEntity(entity, "action_execution_receipts");
            entity.Property(e => e.ProposalId).HasColumnName("proposal_id").IsRequired();
            entity.Property(e => e.ExecutionIdempotencyKey).HasColumnName("execution_idempotency_key").HasMaxLength(120).IsRequired();
            entity.Property(e => e.ActionType).HasColumnName("action_type").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ExternalReference).HasColumnName("external_reference").HasMaxLength(255);
            entity.Property(e => e.ResultJson).HasColumnName("result_json");
            entity.Property(e => e.ErrorMessage).HasColumnName("error_message").HasMaxLength(2000);

            entity.HasIndex(e => new { e.TenantId, e.ExecutionIdempotencyKey }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.ProposalId });
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("audit_logs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").IsRequired();
            entity.Property(e => e.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(e => e.ActorType).HasColumnName("actor_type").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Action).HasColumnName("action").HasMaxLength(150).IsRequired();
            entity.Property(e => e.EntityType).HasColumnName("entity_type").HasMaxLength(100).IsRequired();
            entity.Property(e => e.EntityId).HasColumnName("entity_id").HasMaxLength(150);
            entity.Property(e => e.PayloadBeforeJson).HasColumnName("payload_before_json");
            entity.Property(e => e.PayloadAfterJson).HasColumnName("payload_after_json");
            entity.Property(e => e.IpAddress).HasColumnName("ip_address").HasMaxLength(64);
            entity.Property(e => e.OccurredAt).HasColumnName("occurred_at").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(e => e.TenantId);
            entity.HasIndex(e => new { e.TenantId, e.OccurredAt });
            entity.HasIndex(e => new { e.TenantId, e.Action });
            entity.HasIndex(e => new { e.TenantId, e.EntityType });

            entity.HasQueryFilter(e => IsPlatformAdmin || (CurrentTenantId.HasValue && e.TenantId == CurrentTenantId.GetValueOrDefault()));
        });

        modelBuilder.Entity<Anomaly>(entity =>
        {
            ConfigureStrictTenantScopedEntity(entity, "anomalies");
            entity.Property(e => e.RuleCode).HasColumnName("rule_code").HasMaxLength(100).IsRequired();
            entity.Property(e => e.DedupKey).HasColumnName("dedup_key").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Severity).HasColumnName("severity").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Title).HasColumnName("title").HasMaxLength(255).IsRequired();
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(2000).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.SnoozedUntil).HasColumnName("snoozed_until");
            entity.Property(e => e.DetectedAt).HasColumnName("detected_at").IsRequired();
            entity.Property(e => e.AcknowledgedAt).HasColumnName("acknowledged_at");
            entity.Property(e => e.AcknowledgedByUserId).HasColumnName("acknowledged_by");
            entity.Property(e => e.ResolvedAt).HasColumnName("resolved_at");
            entity.Property(e => e.ResolvedByUserId).HasColumnName("resolved_by");
            entity.Property(e => e.VisibleRoles).HasColumnName("visible_roles").HasMaxLength(255).IsRequired();
            entity.Property(e => e.SuggestedActionType).HasColumnName("suggested_action_type").HasMaxLength(100);
            entity.Property(e => e.SuggestedProposalId).HasColumnName("suggested_proposal_id");
            entity.Property(e => e.EntityType).HasColumnName("entity_type").HasMaxLength(100);
            entity.Property(e => e.EntityId).HasColumnName("entity_id");
            entity.Property(e => e.MetadataJson).HasColumnName("metadata_json").IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.DedupKey });
            entity.HasIndex(e => new { e.TenantId, e.Status, e.DetectedAt });
        });

        modelBuilder.Entity<TenantAlertRule>(entity =>
        {
            ConfigureStrictTenantScopedEntity(entity, "tenant_alert_rules");
            entity.Property(e => e.RuleType).HasColumnName("rule_type").HasMaxLength(100).IsRequired();
            entity.Property(e => e.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(500).IsRequired();
            entity.Property(e => e.IsEnabled).HasColumnName("is_enabled").IsRequired();
            entity.Property(e => e.ThresholdValue).HasColumnName("threshold_value").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.ThresholdUnit).HasColumnName("threshold_unit").HasMaxLength(50).IsRequired();
            entity.Property(e => e.ConfigJson).HasColumnName("config_json").IsRequired();
            entity.Property(e => e.VisibleRoles).HasColumnName("visible_roles").HasMaxLength(255).IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.RuleType }).IsUnique();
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

    private void ConfigureStrictTenantScopedEntity<TEntity>(EntityTypeBuilder<TEntity> entity, string tableName)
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
