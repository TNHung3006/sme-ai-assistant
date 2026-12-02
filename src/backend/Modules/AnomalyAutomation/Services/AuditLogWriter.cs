using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

/// <summary>
/// Append-only audit writer persisting <see cref="AuditEntry"/> records into <c>audit_logs</c>.
/// </summary>
public sealed class AuditLogWriter : IAuditWriter
{
    private readonly AnomalyAutomationDbContext _db;
    private readonly TimeProvider _timeProvider;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public AuditLogWriter(
        AnomalyAutomationDbContext db,
        TimeProvider timeProvider,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _db = db;
        _timeProvider = timeProvider;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var now = _timeProvider.GetUtcNow();
        var occurredAt = entry.OccurredAt ?? now;
        var effectiveTenantId = entry.TenantId ?? Guid.Empty;
        var ipAddress = string.IsNullOrWhiteSpace(entry.IpAddress)
            ? _httpContextAccessor?.HttpContext?.Connection.RemoteIpAddress?.ToString()
            : entry.IpAddress.Trim();

        var actorType = string.IsNullOrWhiteSpace(entry.ActorType) ? AuditActorTypes.System : entry.ActorType.Trim();
        var action = string.IsNullOrWhiteSpace(entry.Action) ? "Unknown" : entry.Action.Trim();
        var entityType = string.IsNullOrWhiteSpace(entry.EntityType) ? "Unknown" : entry.EntityType.Trim();

        await SqliteRetryHelper.ExecuteAsync(async token =>
        {
            return await _db.ExecuteInTenantTransactionAsync(effectiveTenantId, async txToken =>
            {
                var log = new AuditLog
                {
                    TenantId = effectiveTenantId,
                    ActorUserId = entry.ActorUserId,
                    ActorType = actorType.Length > 50 ? actorType[..50] : actorType,
                    Action = action.Length > 150 ? action[..150] : action,
                    EntityType = entityType.Length > 100 ? entityType[..100] : entityType,
                    EntityId = entry.EntityId is not null && entry.EntityId.Length > 150 ? entry.EntityId[..150] : entry.EntityId,
                    PayloadBeforeJson = entry.PayloadBeforeJson,
                    PayloadAfterJson = entry.PayloadAfterJson,
                    IpAddress = ipAddress is not null && ipAddress.Length > 64 ? ipAddress[..64] : ipAddress,
                    OccurredAt = occurredAt,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _db.AuditLogs.Add(log);
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(log).State = EntityState.Detached;
                return true;
            }, token).ConfigureAwait(false);
        }, () => _db.ChangeTracker.Clear(), ct).ConfigureAwait(false);
    }
}
