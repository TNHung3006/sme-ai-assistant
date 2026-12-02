using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public interface IAuditQueryService
{
    Task<Result<IReadOnlyList<AuditLogDto>>> ListLogsAsync(AuditLogFilter? filter = null, CancellationToken ct = default);
}

public sealed class AuditQueryService : IAuditQueryService
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    private readonly AnomalyAutomationDbContext _db;
    private readonly ITenantContext _tenantContext;

    public AuditQueryService(AnomalyAutomationDbContext db, ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tenantContext);
        _db = db;
        _tenantContext = tenantContext;
    }

    public async Task<Result<IReadOnlyList<AuditLogDto>>> ListLogsAsync(
        AuditLogFilter? filter = null,
        CancellationToken ct = default)
    {
        var effectiveFilter = filter ?? new AuditLogFilter();
        var page = Math.Max(1, effectiveFilter.Page);
        var pageSize = Math.Clamp(effectiveFilter.PageSize <= 0 ? DefaultPageSize : effectiveFilter.PageSize, 1, MaxPageSize);
        var offset = (page - 1) * pageSize;

        if (_tenantContext.IsPlatformAdmin && !_tenantContext.TenantId.HasValue)
        {
            if (effectiveFilter.TenantId.HasValue)
            {
                var scoped = await _db.ExecuteInTenantTransactionAsync(effectiveFilter.TenantId.Value, token =>
                    QueryLogsCore(effectiveFilter.TenantId.Value, effectiveFilter, pageSize, offset, token), ct)
                    .ConfigureAwait(false);
                return Result<IReadOnlyList<AuditLogDto>>.Success(scoped);
            }

            if (_db.Database.IsNpgsql())
            {
                var action = string.IsNullOrWhiteSpace(effectiveFilter.Action) ? null : effectiveFilter.Action.Trim();
                var entityType = string.IsNullOrWhiteSpace(effectiveFilter.EntityType) ? null : effectiveFilter.EntityType.Trim();
                var actorType = string.IsNullOrWhiteSpace(effectiveFilter.ActorType) ? null : effectiveFilter.ActorType.Trim();

                var pgLogs = await _db.AuditLogs
                    .FromSqlInterpolated($"""
                        SELECT id, tenant_id, actor_user_id, actor_type, action, entity_type, entity_id,
                               payload_before_json, payload_after_json, ip_address, occurred_at, created_at, updated_at
                        FROM fn_list_platform_audit_logs({action}, {entityType}, {actorType}, {pageSize}, {offset})
                        """)
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                return Result<IReadOnlyList<AuditLogDto>>.Success(pgLogs.Select(MapDto).ToList());
            }

            var allLogs = await QueryLogsCore(null, effectiveFilter, pageSize, offset, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<AuditLogDto>>.Success(allLogs);
        }

        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return Result<IReadOnlyList<AuditLogDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(_tenantContext.WorkspaceRole, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<IReadOnlyList<AuditLogDto>>.Failure("FORBIDDEN_ROLE", "Only workspace Owner or PlatformAdmin can view audit logs.");
        }

        var currentTenantId = _tenantContext.TenantId.Value;
        if (effectiveFilter.TenantId.HasValue && effectiveFilter.TenantId.Value != currentTenantId)
        {
            return Result<IReadOnlyList<AuditLogDto>>.Failure("TENANT_ACCESS_DENIED", "Cannot query audit logs for another tenant.");
        }

        var tenantLogs = await _db.ExecuteInTenantTransactionAsync(currentTenantId, token =>
            QueryLogsCore(currentTenantId, effectiveFilter, pageSize, offset, token), ct).ConfigureAwait(false);

        return Result<IReadOnlyList<AuditLogDto>>.Success(tenantLogs);
    }

    private async Task<List<AuditLogDto>> QueryLogsCore(
        Guid? tenantId,
        AuditLogFilter filter,
        int pageSize,
        int offset,
        CancellationToken ct)
    {
        var query = _db.AuditLogs.AsNoTracking().AsQueryable();

        if (tenantId.HasValue)
        {
            query = query.Where(l => l.TenantId == tenantId.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.Action))
        {
            var action = filter.Action.Trim();
            query = query.Where(l => l.Action == action);
        }

        if (!string.IsNullOrWhiteSpace(filter.EntityType))
        {
            var entityType = filter.EntityType.Trim();
            query = query.Where(l => l.EntityType == entityType);
        }

        if (!string.IsNullOrWhiteSpace(filter.ActorType))
        {
            var actorType = filter.ActorType.Trim();
            query = query.Where(l => l.ActorType == actorType);
        }

        var rows = await query
            .OrderByDescending(l => l.OccurredAt)
            .ThenByDescending(l => l.CreatedAt)
            .Skip(offset)
            .Take(pageSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Select(MapDto).ToList();
    }

    private static AuditLogDto MapDto(AuditLog l) => new(
        l.Id,
        l.TenantId,
        l.ActorUserId,
        l.ActorType,
        l.Action,
        l.EntityType,
        l.EntityId,
        l.PayloadBeforeJson,
        l.PayloadAfterJson,
        l.IpAddress,
        l.OccurredAt,
        l.CreatedAt);
}
