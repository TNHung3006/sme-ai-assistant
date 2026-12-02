namespace SmeAssistant.Modules.IdentityTenancy.Contracts;

public sealed record LoginRequest(string Email, string Password, Guid? TenantId = null);

public sealed record SwitchTenantRequest(Guid TenantId);

public sealed record AcceptInvitationRequest(string Token, string Password, string FullName);

public sealed record UserProfileDto(Guid Id, string Email, string FullName, string SystemRole);

public sealed record WorkspaceSummaryDto(Guid TenantId, string TenantName, string TenantSlug, string Role);

public sealed record AuthResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    UserProfileDto User,
    Guid? TenantId,
    string? Role,
    IReadOnlyList<WorkspaceSummaryDto> Workspaces);

public sealed record AuthSessionResult(
    AuthResponse Response,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt);

public sealed record CurrentUserResponse(
    Guid UserId,
    string Email,
    string FullName,
    string SystemRole,
    Guid? TenantId,
    string? Role,
    IReadOnlyList<WorkspaceSummaryDto> Workspaces);

public sealed record ProvisionTenantRequest(
    string Name,
    string Slug,
    string Plan = "Starter",
    string Timezone = "Asia/Ho_Chi_Minh",
    string CurrencyCode = "VND",
    string ReplyToEmail = "",
    long MonthlyTokenQuota = 1_000_000,
    string OwnerEmail = "",
    int? WarehousePrMaxQtyLimit = null,
    string? SettingsJson = null);

public sealed record TenantDto(
    Guid Id,
    string Name,
    string Slug,
    string Plan,
    string Timezone,
    string CurrencyCode,
    string ReplyToEmail,
    long MonthlyTokenQuota,
    string SettingsJson,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record OwnerInvitationDto(
    Guid Id,
    string Email,
    string Role,
    DateTimeOffset ExpiresAt,
    string InviteToken);

public sealed record ProvisionTenantResponse(
    TenantDto Tenant,
    OwnerInvitationDto OwnerInvitation);

public sealed record UpdateTenantQuotaRequest(long MonthlyTokenQuota);

public sealed record SetTenantActiveRequest(bool IsActive);

public sealed record InviteMemberRequest(string Email, string Role);

public sealed record InviteMemberResponse(
    Guid Id,
    Guid TenantId,
    string Email,
    string Role,
    DateTimeOffset ExpiresAt,
    string InviteToken);

public sealed record WorkspaceMemberDto(
    Guid MembershipId,
    Guid TenantId,
    Guid UserId,
    string Email,
    string FullName,
    string Role,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record UpdateMemberRoleRequest(string Role);
