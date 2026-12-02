using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

/// <summary>
/// Manages tenant-scoped API sync keys and authenticates incoming <c>X-API-Key</c> credentials.
/// </summary>
public interface IApiSyncKeyService
{
    Task<Result<CreateApiSyncKeyResponse>> CreateKeyAsync(Guid tenantId, CreateApiSyncKeyRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<ApiSyncKeyDto>> ListKeysAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result> RevokeKeyAsync(Guid tenantId, Guid keyId, CancellationToken ct = default);
    Task<Result<AuthenticatedApiSyncKey>> AuthenticateKeyAsync(string rawApiKey, CancellationToken ct = default);
}

public sealed class ApiSyncKeyService : IApiSyncKeyService
{
    private const string KeyPrefixToken = "sme_sync_";
    private const int DisplayPrefixLength = 14;

    private readonly IdentityDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public ApiSyncKeyService(
        IdentityDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<CreateApiSyncKeyResponse>> CreateKeyAsync(
        Guid tenantId,
        CreateApiSyncKeyRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Result<CreateApiSyncKeyResponse>.Failure("INVALID_API_KEY_NAME", "API key name is required.");
        }

        var trimmedName = request.Name.Trim();
        if (trimmedName.Length > 200)
        {
            return Result<CreateApiSyncKeyResponse>.Failure("INVALID_API_KEY_NAME", "API key name cannot exceed 200 characters.");
        }

        var normalizedScopes = NormalizeScopes(request.Scopes);
        if (normalizedScopes is null || normalizedScopes.Count == 0)
        {
            return Result<CreateApiSyncKeyResponse>.Failure(
                "INVALID_API_KEY_SCOPES",
                $"At least one valid scope is required ({string.Join(", ", ApiSyncScopes.OrderedAll)}).");
        }

        var now = _timeProvider.GetUtcNow();
        if (request.ExpiresAt.HasValue && request.ExpiresAt.Value <= now)
        {
            return Result<CreateApiSyncKeyResponse>.Failure("INVALID_API_KEY_EXPIRY", "Expiration timestamp must be in the future.");
        }

        var tenant = await _db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            .ConfigureAwait(false);

        if (tenant is null || !tenant.IsActive)
        {
            return Result<CreateApiSyncKeyResponse>.Failure("TENANT_INACTIVE", "Workspace tenant is missing or inactive.");
        }

        var rawKey = $"{KeyPrefixToken}{TokenCryptoHelper.GenerateOpaqueToken()}";
        var keyPrefix = rawKey[..Math.Min(DisplayPrefixLength, rawKey.Length)];
        var keyHash = TokenCryptoHelper.Sha256Hex(rawKey);

        var entity = new ApiSyncKey
        {
            TenantId = tenantId,
            Name = trimmedName,
            KeyPrefix = keyPrefix,
            KeyHash = keyHash,
            Scopes = string.Join(',', normalizedScopes),
            ExpiresAt = request.ExpiresAt,
            CreatedBy = _tenantContext.UserId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            _db.ApiSyncKeys.Add(entity);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            "Human",
            "Workspace.ApiSyncKeyCreated",
            "ApiSyncKey",
            entity.Id.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                entity.Name,
                entity.KeyPrefix,
                scopes = normalizedScopes,
                entity.ExpiresAt
            }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<CreateApiSyncKeyResponse>.Success(new CreateApiSyncKeyResponse(
            entity.Id,
            entity.TenantId,
            entity.Name,
            entity.KeyPrefix,
            normalizedScopes,
            entity.ExpiresAt,
            entity.CreatedAt,
            rawKey));
    }

    public async Task<IReadOnlyList<ApiSyncKeyDto>> ListKeysAsync(Guid tenantId, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var rows = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ApiSyncKeys
                .AsNoTracking()
                .Where(k => k.TenantId == tenantId)
                .OrderByDescending(k => k.CreatedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        return rows.Select(k => MapDto(k, now)).ToList();
    }

    public async Task<Result> RevokeKeyAsync(Guid tenantId, Guid keyId, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var outcome = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var key = await _db.ApiSyncKeys
                .FirstOrDefaultAsync(k => k.Id == keyId && k.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (key is null)
            {
                return (Result: Result.Failure("API_KEY_NOT_FOUND", "API sync key was not found."), KeyPrefix: (string?)null, AlreadyRevoked: false);
            }

            if (key.RevokedAt.HasValue)
            {
                return (Result: Result.Success(), KeyPrefix: (string?)key.KeyPrefix, AlreadyRevoked: true);
            }

            key.RevokedAt = now;
            key.UpdatedAt = now;
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return (Result: Result.Success(), KeyPrefix: (string?)key.KeyPrefix, AlreadyRevoked: false);
        }, ct).ConfigureAwait(false);

        if (outcome.Result.IsSuccess && !outcome.AlreadyRevoked)
        {
            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                _tenantContext.UserId,
                "Human",
                "Workspace.ApiSyncKeyRevoked",
                "ApiSyncKey",
                keyId.ToString("D"),
                PayloadAfterJson: JsonSerializer.Serialize(new { keyPrefix = outcome.KeyPrefix, revokedAt = now }),
                OccurredAt: now), ct).ConfigureAwait(false);
        }

        return outcome.Result;
    }

    public async Task<Result<AuthenticatedApiSyncKey>> AuthenticateKeyAsync(string rawApiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawApiKey))
        {
            return Result<AuthenticatedApiSyncKey>.Failure("INVALID_API_KEY", "API key is missing.");
        }

        var trimmed = rawApiKey.Trim();
        if (!trimmed.StartsWith(KeyPrefixToken, StringComparison.Ordinal))
        {
            return Result<AuthenticatedApiSyncKey>.Failure("INVALID_API_KEY", "API key is invalid.");
        }

        var keyHash = TokenCryptoHelper.Sha256Hex(trimmed);
        var lookup = await LookupByHashAsync(keyHash, ct).ConfigureAwait(false);
        if (lookup is null)
        {
            return Result<AuthenticatedApiSyncKey>.Failure("INVALID_API_KEY", "API key is invalid.");
        }

        if (lookup.RevokedAt.HasValue)
        {
            return Result<AuthenticatedApiSyncKey>.Failure("API_KEY_REVOKED", "API key has been revoked.");
        }

        var now = _timeProvider.GetUtcNow();
        if (lookup.ExpiresAt.HasValue && lookup.ExpiresAt.Value <= now)
        {
            return Result<AuthenticatedApiSyncKey>.Failure("API_KEY_EXPIRED", "API key has expired.");
        }

        if (!lookup.TenantIsActive)
        {
            return Result<AuthenticatedApiSyncKey>.Failure("TENANT_INACTIVE", "Workspace tenant is inactive.");
        }

        await TouchLastUsedAsync(lookup.TenantId, lookup.Id, now, ct).ConfigureAwait(false);

        return Result<AuthenticatedApiSyncKey>.Success(new AuthenticatedApiSyncKey(
            lookup.Id,
            lookup.TenantId,
            lookup.Name,
            lookup.KeyPrefix,
            ParseScopes(lookup.Scopes)));
    }

    private async Task TouchLastUsedAsync(Guid tenantId, Guid keyId, DateTimeOffset now, CancellationToken ct)
    {
        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            if (_db.Database.IsRelational())
            {
                await _db.ApiSyncKeys
                    .Where(k => k.Id == keyId && k.TenantId == tenantId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(k => k.LastUsedAt, now)
                        .SetProperty(k => k.UpdatedAt, now), token)
                    .ConfigureAwait(false);
            }
            else
            {
                var tracked = await _db.ApiSyncKeys
                    .FirstOrDefaultAsync(k => k.Id == keyId && k.TenantId == tenantId, token)
                    .ConfigureAwait(false);
                if (tracked is not null)
                {
                    tracked.LastUsedAt = now;
                    tracked.UpdatedAt = now;
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                }
            }

            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<ApiSyncKeyLookupRow?> LookupByHashAsync(string keyHash, CancellationToken ct)
    {
        if (_db.Database.IsNpgsql())
        {
            return await _db.Database
                .SqlQuery<ApiSyncKeyLookupRow>($"""
                    SELECT
                        id AS "Id",
                        tenant_id AS "TenantId",
                        name AS "Name",
                        key_prefix AS "KeyPrefix",
                        key_hash AS "KeyHash",
                        scopes AS "Scopes",
                        expires_at AS "ExpiresAt",
                        revoked_at AS "RevokedAt",
                        last_used_at AS "LastUsedAt",
                        created_by AS "CreatedBy",
                        created_at AS "CreatedAt",
                        updated_at AS "UpdatedAt",
                        tenant_is_active AS "TenantIsActive"
                    FROM public.fn_lookup_api_sync_key_by_hash({keyHash})
                    """)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        return await _db.ApiSyncKeys
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(k => k.KeyHash == keyHash)
            .Join(
                _db.Tenants.AsNoTracking(),
                k => k.TenantId,
                t => t.Id,
                (k, t) => new ApiSyncKeyLookupRow
                {
                    Id = k.Id,
                    TenantId = k.TenantId,
                    Name = k.Name,
                    KeyPrefix = k.KeyPrefix,
                    KeyHash = k.KeyHash,
                    Scopes = k.Scopes,
                    ExpiresAt = k.ExpiresAt,
                    RevokedAt = k.RevokedAt,
                    LastUsedAt = k.LastUsedAt,
                    CreatedBy = k.CreatedBy,
                    CreatedAt = k.CreatedAt,
                    UpdatedAt = k.UpdatedAt,
                    TenantIsActive = t.IsActive
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private static List<string>? NormalizeScopes(IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Count == 0)
        {
            return null;
        }

        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in scopes)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || !ApiSyncScopes.All.Contains(trimmed))
            {
                return null;
            }

            selected.Add(trimmed);
        }

        return ApiSyncScopes.OrderedAll.Where(selected.Contains).ToList();
    }

    private static IReadOnlyList<string> ParseScopes(string scopes)
        => string.IsNullOrWhiteSpace(scopes)
            ? []
            : scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static ApiSyncKeyDto MapDto(ApiSyncKey key, DateTimeOffset now)
    {
        var isActive = !key.RevokedAt.HasValue && (!key.ExpiresAt.HasValue || key.ExpiresAt.Value > now);
        return new ApiSyncKeyDto(
            key.Id,
            key.TenantId,
            key.Name,
            key.KeyPrefix,
            ParseScopes(key.Scopes),
            key.ExpiresAt,
            key.RevokedAt,
            key.LastUsedAt,
            key.CreatedBy,
            key.CreatedAt,
            isActive);
    }

    private sealed class ApiSyncKeyLookupRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string KeyPrefix { get; set; } = string.Empty;
        public string KeyHash { get; set; } = string.Empty;
        public string Scopes { get; set; } = string.Empty;
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        public Guid? CreatedBy { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public bool TenantIsActive { get; set; }
    }
}
