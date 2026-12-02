using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

public interface IAuthService
{
    Task<Result<AuthSessionResult>> LoginAsync(LoginRequest request, CancellationToken ct = default);
    Task<Result<AuthSessionResult>> RefreshAsync(string refreshToken, CancellationToken ct = default);
    Task<Result<AuthSessionResult>> SwitchTenantAsync(Guid userId, Guid targetTenantId, CancellationToken ct = default);
    Task<Result<AuthSessionResult>> AcceptInvitationAsync(AcceptInvitationRequest request, CancellationToken ct = default);
    Task<Result<CurrentUserResponse>> GetCurrentSessionAsync(Guid userId, Guid? tenantId, CancellationToken ct = default);
}

public sealed class AuthService : IAuthService
{
    private readonly IdentityDbContext _db;
    private readonly JwtOptions _jwtOptions;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public AuthService(
        IdentityDbContext db,
        Microsoft.Extensions.Options.IOptions<JwtOptions> jwtOptions,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _jwtOptions = jwtOptions.Value;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<AuthSessionResult>> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Result<AuthSessionResult>.Failure("INVALID_CREDENTIALS", "Email and password are required.");
        }

        var normalizedEmail = TokenCryptoHelper.NormalizeEmail(request.Email);
        var user = await _db.Users
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, ct)
            .ConfigureAwait(false);

        if (user is null || !BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            return Result<AuthSessionResult>.Failure("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        if (!user.IsActive)
        {
            return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadWorkspacesForTenantAsync(user.Id, request.TenantId, ct).ConfigureAwait(false);

        if (string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal) && !request.TenantId.HasValue)
        {
            var adminSession = await IssueSessionAsync(user, null, null, null, workspaces, ct).ConfigureAwait(false);
            await WriteAuditAsync(null, user.Id, "PlatformAdmin", "Auth.Login", "User", user.Id.ToString("D"), ct)
                .ConfigureAwait(false);
            return Result<AuthSessionResult>.Success(adminSession);
        }

        var selected = request.TenantId.HasValue
            ? workspaces.FirstOrDefault(w => w.TenantId == request.TenantId.Value)
            : workspaces.FirstOrDefault();

        if (selected is null)
        {
            return request.TenantId.HasValue
                ? Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "User does not have active access to the specified workspace.")
                : Result<AuthSessionResult>.Failure("NO_ACTIVE_WORKSPACE", "User does not belong to any active workspace.");
        }

        var session = await IssueSessionAsync(user, selected.TenantId, selected.Role, null, workspaces, ct)
            .ConfigureAwait(false);
        await WriteAuditAsync(selected.TenantId, user.Id, "Human", "Auth.Login", "User", user.Id.ToString("D"), ct)
            .ConfigureAwait(false);
        return Result<AuthSessionResult>.Success(session);
    }

    public async Task<Result<AuthSessionResult>> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return Result<AuthSessionResult>.Failure("INVALID_REFRESH_TOKEN", "Refresh token is required.");
        }

        var tokenHash = TokenCryptoHelper.Sha256Hex(refreshToken);
        var existing = await _db.RefreshTokens
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return Result<AuthSessionResult>.Failure("INVALID_REFRESH_TOKEN", "Refresh token is invalid.");
        }

        var now = _timeProvider.GetUtcNow();

        if (existing.RevokedAt.HasValue)
        {
            var familyTokens = await _db.RefreshTokens
                .Where(t => t.FamilyId == existing.FamilyId && t.RevokedAt == null)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var familyToken in familyTokens)
            {
                familyToken.RevokedAt = now;
            }

            if (familyTokens.Count > 0)
            {
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await WriteAuditAsync(
                    existing.TenantId,
                    existing.UserId,
                    "Human",
                    "Auth.RefreshTokenReuseDetected",
                    "RefreshTokenFamily",
                    existing.FamilyId.ToString("D"),
                    ct)
                .ConfigureAwait(false);

            return Result<AuthSessionResult>.Failure(
                "REFRESH_TOKEN_REUSED",
                "Revoked refresh token reuse detected. Token family has been revoked.");
        }

        if (existing.ExpiresAt <= now)
        {
            return Result<AuthSessionResult>.Failure("REFRESH_TOKEN_EXPIRED", "Refresh token has expired.");
        }

        var user = await _db.Users
            .FirstOrDefaultAsync(u => u.Id == existing.UserId, ct)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
        {
            existing.RevokedAt = now;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadWorkspacesForTenantAsync(user.Id, existing.TenantId, ct).ConfigureAwait(false);
        string? activeRole = null;

        if (existing.TenantId.HasValue)
        {
            var membership = workspaces.FirstOrDefault(w => w.TenantId == existing.TenantId.Value);
            if (membership is null)
            {
                existing.RevokedAt = now;
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Workspace membership or tenant is no longer active.");
            }

            activeRole = membership.Role;
        }
        else if (!string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal))
        {
            existing.RevokedAt = now;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Workspace context is missing.");
        }

        var nextSession = await IssueSessionAsync(
                user,
                existing.TenantId,
                activeRole,
                existing.FamilyId,
                workspaces,
                ct,
                tokenToRevoke: existing)
            .ConfigureAwait(false);

        return Result<AuthSessionResult>.Success(nextSession);
    }

    public async Task<Result<AuthSessionResult>> SwitchTenantAsync(Guid userId, Guid targetTenantId, CancellationToken ct = default)
    {
        var user = await _db.Users
            .FirstOrDefaultAsync(u => u.Id == userId, ct)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
        {
            return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadWorkspacesForTenantAsync(userId, targetTenantId, ct).ConfigureAwait(false);
        var target = workspaces.FirstOrDefault(w => w.TenantId == targetTenantId);
        if (target is null)
        {
            return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Target workspace is inactive or user is not an active member.");
        }

        var session = await IssueSessionAsync(user, target.TenantId, target.Role, null, workspaces, ct)
            .ConfigureAwait(false);
        await WriteAuditAsync(target.TenantId, user.Id, "Human", "Auth.SwitchTenant", "Tenant", target.TenantId.ToString("D"), ct)
            .ConfigureAwait(false);
        return Result<AuthSessionResult>.Success(session);
    }

    public async Task<Result<AuthSessionResult>> AcceptInvitationAsync(AcceptInvitationRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return Result<AuthSessionResult>.Failure("INVITATION_NOT_FOUND", "Invitation token is required.");
        }

        var tokenHash = TokenCryptoHelper.Sha256Hex(request.Token.Trim());
        var now = _timeProvider.GetUtcNow();

        var invitation = await _db.TenantInvitations
            .IgnoreQueryFilters()
            .Include(i => i.Tenant)
            .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, ct)
            .ConfigureAwait(false);

        if (invitation is null)
        {
            return Result<AuthSessionResult>.Failure("INVITATION_NOT_FOUND", "Invitation token was not found.");
        }

        if (invitation.AcceptedAt.HasValue)
        {
            return Result<AuthSessionResult>.Failure("INVITATION_ALREADY_ACCEPTED", "Invitation has already been accepted.");
        }

        if (invitation.ExpiresAt <= now)
        {
            return Result<AuthSessionResult>.Failure("INVITATION_EXPIRED", "Invitation token has expired.");
        }

        if (invitation.Tenant is null || !invitation.Tenant.IsActive)
        {
            return Result<AuthSessionResult>.Failure("TENANT_INACTIVE", "Workspace tenant is inactive.");
        }

        var normalizedEmail = TokenCryptoHelper.NormalizeEmail(invitation.Email);
        var user = await _db.Users
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, ct)
            .ConfigureAwait(false);

        if (user is not null)
        {
            if (!user.IsActive)
            {
                return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
            }

            if (string.IsNullOrWhiteSpace(request.Password) || !BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
            {
                return Result<AuthSessionResult>.Failure("INVALID_CREDENTIALS", "Existing account password verification failed.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 8)
            {
                return Result<AuthSessionResult>.Failure("INVALID_PASSWORD", "Password must be at least 8 characters.");
            }

            if (string.IsNullOrWhiteSpace(request.FullName))
            {
                return Result<AuthSessionResult>.Failure("INVALID_FULL_NAME", "Full name is required.");
            }

            user = new User
            {
                Email = normalizedEmail,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
                FullName = request.FullName.Trim(),
                SystemRole = SystemRoles.User,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Users.Add(user);
        }

        var membership = await _db.TenantMemberships
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.TenantId == invitation.TenantId && m.UserId == user.Id, ct)
            .ConfigureAwait(false);

        if (membership is null)
        {
            membership = new TenantMembership
            {
                TenantId = invitation.TenantId,
                UserId = user.Id,
                Role = invitation.Role,
                Status = MembershipStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.TenantMemberships.Add(membership);
        }
        else
        {
            membership.Role = invitation.Role;
            membership.Status = MembershipStatus.Active;
            membership.UpdatedAt = now;
        }

        invitation.AcceptedAt = now;
        invitation.UpdatedAt = now;

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        var workspaces = await LoadWorkspacesForTenantAsync(user.Id, invitation.TenantId, ct).ConfigureAwait(false);
        var session = await IssueSessionAsync(user, invitation.TenantId, invitation.Role, null, workspaces, ct)
            .ConfigureAwait(false);

        await WriteAuditAsync(
                invitation.TenantId,
                user.Id,
                "Human",
                "Auth.AcceptInvitation",
                "TenantInvitation",
                invitation.Id.ToString("D"),
                ct)
            .ConfigureAwait(false);

        return Result<AuthSessionResult>.Success(session);
    }

    public async Task<Result<CurrentUserResponse>> GetCurrentSessionAsync(Guid userId, Guid? tenantId, CancellationToken ct = default)
    {
        var user = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
        {
            return Result<CurrentUserResponse>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadWorkspacesForTenantAsync(userId, tenantId, ct).ConfigureAwait(false);
        string? role = null;
        if (tenantId.HasValue)
        {
            var current = workspaces.FirstOrDefault(w => w.TenantId == tenantId.Value);
            role = current?.Role;
        }

        return Result<CurrentUserResponse>.Success(new CurrentUserResponse(
            user.Id,
            user.Email,
            user.FullName,
            user.SystemRole,
            tenantId,
            role,
            workspaces));
    }

    private Task<IReadOnlyList<WorkspaceSummaryDto>> LoadWorkspacesForTenantAsync(
        Guid userId,
        Guid? tenantId,
        CancellationToken ct)
        => tenantId.HasValue
            ? _db.ExecuteInTenantTransactionAsync(tenantId.Value, token => LoadActiveWorkspacesAsync(userId, token), ct)
            : LoadActiveWorkspacesAsync(userId, ct);

    private async Task<IReadOnlyList<WorkspaceSummaryDto>> LoadActiveWorkspacesAsync(Guid userId, CancellationToken ct)
    {
        return await _db.TenantMemberships
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.Status == MembershipStatus.Active && m.Tenant != null && m.Tenant.IsActive)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new WorkspaceSummaryDto(
                m.TenantId,
                m.Tenant!.Name,
                m.Tenant.Slug,
                m.Role))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    private async Task<AuthSessionResult> IssueSessionAsync(
        User user,
        Guid? tenantId,
        string? role,
        Guid? existingFamilyId,
        IReadOnlyList<WorkspaceSummaryDto> workspaces,
        CancellationToken ct,
        RefreshToken? tokenToRevoke = null)
    {
        var now = _timeProvider.GetUtcNow();
        var (accessToken, accessExpiresAt) = TokenCryptoHelper.CreateAccessToken(
            _jwtOptions,
            user.Id,
            user.SystemRole,
            tenantId,
            role,
            now);

        var rawRefreshToken = TokenCryptoHelper.GenerateOpaqueToken();
        var refreshExpiresAt = now.AddDays(_jwtOptions.RefreshTokenDays);
        var refreshEntity = new RefreshToken
        {
            UserId = user.Id,
            TenantId = tenantId,
            TokenHash = TokenCryptoHelper.Sha256Hex(rawRefreshToken),
            FamilyId = existingFamilyId ?? Guid.NewGuid(),
            ExpiresAt = refreshExpiresAt,
            CreatedAt = now
        };

        if (tokenToRevoke is not null)
        {
            tokenToRevoke.RevokedAt = now;
            tokenToRevoke.ReplacedByTokenId = refreshEntity.Id;
        }

        _db.RefreshTokens.Add(refreshEntity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        var response = new AuthResponse(
            accessToken,
            accessExpiresAt,
            new UserProfileDto(user.Id, user.Email, user.FullName, user.SystemRole),
            tenantId,
            role,
            workspaces);

        return new AuthSessionResult(response, rawRefreshToken, refreshExpiresAt);
    }

    private Task WriteAuditAsync(
        Guid? tenantId,
        Guid? actorUserId,
        string actorType,
        string action,
        string entityType,
        string entityId,
        CancellationToken ct)
    {
        return _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            actorUserId,
            actorType,
            action,
            entityType,
            entityId,
            OccurredAt: _timeProvider.GetUtcNow()), ct);
    }
}
