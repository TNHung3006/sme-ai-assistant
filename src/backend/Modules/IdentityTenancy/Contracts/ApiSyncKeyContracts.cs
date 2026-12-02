namespace SmeAssistant.Modules.IdentityTenancy.Contracts;

public sealed record CreateApiSyncKeyRequest(
    string Name,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt = null);

public sealed record ApiSyncKeyDto(
    Guid Id,
    Guid TenantId,
    string Name,
    string KeyPrefix,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt,
    bool IsActive);

public sealed record CreateApiSyncKeyResponse(
    Guid Id,
    Guid TenantId,
    string Name,
    string KeyPrefix,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    string PlaintextKey);

public sealed record AuthenticatedApiSyncKey(
    Guid Id,
    Guid TenantId,
    string Name,
    string KeyPrefix,
    IReadOnlyList<string> Scopes);
