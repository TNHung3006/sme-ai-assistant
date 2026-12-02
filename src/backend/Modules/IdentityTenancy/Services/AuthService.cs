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
    Task<Result> LogoutAsync(string? refreshToken, CancellationToken ct = default);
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
            .AsNoTracking()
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

        var workspaces = await LoadActiveWorkspacesAsync(user.Id, ct).ConfigureAwait(false);

        if (string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal) && !request.TenantId.HasValue)
        {
            var adminSession = await IssueNewSessionAsync(user, null, null, null, workspaces, ct).ConfigureAwait(false);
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

        var session = await IssueNewSessionAsync(user, selected.TenantId, selected.Role, null, workspaces, ct)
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
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return Result<AuthSessionResult>.Failure("INVALID_REFRESH_TOKEN", "Refresh token is invalid.");
        }

        var now = _timeProvider.GetUtcNow();

        if (existing.RevokedAt.HasValue)
        {
            return await HandleRefreshTokenReuseAsync(existing, now, ct).ConfigureAwait(false);
        }

        if (existing.ExpiresAt <= now)
        {
            return Result<AuthSessionResult>.Failure("REFRESH_TOKEN_EXPIRED", "Refresh token has expired.");
        }

        var user = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == existing.UserId, ct)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
        {
            await RevokeSingleTokenAsync(existing.Id, now, ct).ConfigureAwait(false);
            return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadActiveWorkspacesAsync(user.Id, ct).ConfigureAwait(false);
        string? activeRole = null;

        if (existing.TenantId.HasValue)
        {
            var membership = workspaces.FirstOrDefault(w => w.TenantId == existing.TenantId.Value);
            if (membership is null)
            {
                await RevokeSingleTokenAsync(existing.Id, now, ct).ConfigureAwait(false);
                return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Workspace membership or tenant is no longer active.");
            }

            activeRole = membership.Role;
        }
        else if (!string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal))
        {
            await RevokeSingleTokenAsync(existing.Id, now, ct).ConfigureAwait(false);
            return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Workspace context is missing.");
        }

        var (replacementEntity, rawReplacementToken) = BuildRefreshToken(user.Id, existing.TenantId, existing.FamilyId, now);
        var rotated = await TryRotateTokenAtomicallyAsync(existing.Id, replacementEntity, now, ct)
            .ConfigureAwait(false);

        if (!rotated)
        {
            return await HandleRefreshTokenReuseAsync(existing, now, ct).ConfigureAwait(false);
        }

        var (accessToken, accessExpiresAt) = TokenCryptoHelper.CreateAccessToken(
            _jwtOptions,
            user.Id,
            user.SystemRole,
            existing.TenantId,
            activeRole,
            now);

        var response = new AuthResponse(
            accessToken,
            accessExpiresAt,
            new UserProfileDto(user.Id, user.Email, user.FullName, user.SystemRole),
            existing.TenantId,
            activeRole,
            workspaces);

        return Result<AuthSessionResult>.Success(new AuthSessionResult(response, rawReplacementToken, replacementEntity.ExpiresAt));
    }

    public async Task<Result> LogoutAsync(string? refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return Result.Success();
        }

        var tokenHash = TokenCryptoHelper.Sha256Hex(refreshToken);
        var existing = await _db.RefreshTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return Result.Success();
        }

        var now = _timeProvider.GetUtcNow();
        await RevokeTokenFamilyAsync(existing.FamilyId, now, ct).ConfigureAwait(false);

        await WriteAuditAsync(
                existing.TenantId,
                existing.UserId,
                existing.TenantId.HasValue ? "Human" : "PlatformAdmin",
                "Auth.Logout",
                "User",
                existing.UserId.ToString("D"),
                ct)
            .ConfigureAwait(false);

        return Result.Success();
    }

    public async Task<Result<AuthSessionResult>> SwitchTenantAsync(Guid userId, Guid targetTenantId, CancellationToken ct = default)
    {
        var user = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
        {
            return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
        }

        var workspaces = await LoadActiveWorkspacesAsync(userId, ct).ConfigureAwait(false);
        var target = workspaces.FirstOrDefault(w => w.TenantId == targetTenantId);
        if (target is null)
        {
            return Result<AuthSessionResult>.Failure("TENANT_ACCESS_DENIED", "Target workspace is inactive or user is not an active member.");
        }

        var session = await IssueNewSessionAsync(user, target.TenantId, target.Role, null, workspaces, ct)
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

        var invitation = await LookupInvitationByTokenHashAsync(tokenHash, ct).ConfigureAwait(false);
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

        if (!invitation.TenantIsActive)
        {
            return Result<AuthSessionResult>.Failure("TENANT_INACTIVE", "Workspace tenant is inactive.");
        }

        var normalizedEmail = TokenCryptoHelper.NormalizeEmail(invitation.Email);
        var existingUser = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, ct)
            .ConfigureAwait(false);

        if (existingUser is not null)
        {
            if (!existingUser.IsActive)
            {
                return Result<AuthSessionResult>.Failure("USER_INACTIVE", "User account is disabled.");
            }

            if (string.IsNullOrWhiteSpace(request.Password) || !BCrypt.Net.BCrypt.Verify(request.Password, existingUser.PasswordHash))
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
        }

        var acceptResult = await _db.ExecuteInTenantTransactionAsync(invitation.TenantId, async token =>
        {
            var trackedInvitation = await _db.TenantInvitations
                .FirstOrDefaultAsync(i => i.Id == invitation.Id, token)
                .ConfigureAwait(false);

            if (trackedInvitation is null || trackedInvitation.AcceptedAt.HasValue)
            {
                return Result<User>.Failure("INVITATION_ALREADY_ACCEPTED", "Invitation has already been accepted.");
            }

            var user = await _db.Users
                .FirstOrDefaultAsync(u => u.Email == normalizedEmail, token)
                .ConfigureAwait(false);

            if (user is null)
            {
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
                .FirstOrDefaultAsync(m => m.TenantId == invitation.TenantId && m.UserId == user.Id, token)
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

            trackedInvitation.AcceptedAt = now;
            trackedInvitation.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<User>.Success(user);
        }, ct).ConfigureAwait(false);

        if (acceptResult.IsFailure || acceptResult.Value is null)
        {
            return Result<AuthSessionResult>.Failure(
                acceptResult.ErrorCode ?? "INVITATION_ACCEPT_FAILED",
                acceptResult.ErrorMessage ?? "Failed to accept invitation.");
        }

        var acceptedUser = acceptResult.Value;
        var workspaces = await LoadActiveWorkspacesAsync(acceptedUser.Id, ct).ConfigureAwait(false);
        var session = await IssueNewSessionAsync(acceptedUser, invitation.TenantId, invitation.Role, null, workspaces, ct)
            .ConfigureAwait(false);

        await WriteAuditAsync(
                invitation.TenantId,
                acceptedUser.Id,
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

        var workspaces = await LoadActiveWorkspacesAsync(userId, ct).ConfigureAwait(false);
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

    private async Task<InvitationLookupRow?> LookupInvitationByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        if (_db.Database.IsNpgsql())
        {
            return await _db.Database
                .SqlQuery<InvitationLookupRow>($"""
                    SELECT
                        id AS "Id",
                        tenant_id AS "TenantId",
                        email AS "Email",
                        role AS "Role",
                        token_hash AS "TokenHash",
                        expires_at AS "ExpiresAt",
                        accepted_at AS "AcceptedAt",
                        invited_by AS "InvitedBy",
                        created_at AS "CreatedAt",
                        updated_at AS "UpdatedAt",
                        tenant_is_active AS "TenantIsActive"
                    FROM public.fn_lookup_invitation_by_token_hash({tokenHash})
                    """)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        return await _db.TenantInvitations
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(i => i.TokenHash == tokenHash)
            .Select(i => new InvitationLookupRow
            {
                Id = i.Id,
                TenantId = i.TenantId,
                Email = i.Email,
                Role = i.Role,
                TokenHash = i.TokenHash,
                ExpiresAt = i.ExpiresAt,
                AcceptedAt = i.AcceptedAt,
                InvitedBy = i.InvitedBy,
                CreatedAt = i.CreatedAt,
                UpdatedAt = i.UpdatedAt,
                TenantIsActive = i.Tenant != null && i.Tenant.IsActive
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<WorkspaceSummaryDto>> LoadActiveWorkspacesAsync(Guid userId, CancellationToken ct)
    {
        if (_db.Database.IsNpgsql())
        {
            var rows = await _db.Database
                .SqlQuery<WorkspaceLookupRow>($"""
                    SELECT
                        tenant_id AS "TenantId",
                        tenant_name AS "TenantName",
                        tenant_slug AS "TenantSlug",
                        role AS "Role"
                    FROM public.fn_list_user_active_workspaces({userId})
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return rows.Select(r => new WorkspaceSummaryDto(r.TenantId, r.TenantName, r.TenantSlug, r.Role)).ToList();
        }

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

    private async Task<bool> TryRotateTokenAtomicallyAsync(
        Guid existingTokenId,
        RefreshToken replacement,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!_db.Database.IsRelational())
        {
            var tracked = await _db.RefreshTokens
                .FirstOrDefaultAsync(t => t.Id == existingTokenId && t.RevokedAt == null, ct)
                .ConfigureAwait(false);

            if (tracked is null)
            {
                return false;
            }

            tracked.RevokedAt = now;
            tracked.ReplacedByTokenId = replacement.Id;
            _db.RefreshTokens.Add(replacement);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }

        return await _db.ExecuteInTransactionAsync(async token =>
        {
            var affected = await _db.RefreshTokens
                .Where(t => t.Id == existingTokenId && t.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.RevokedAt, now)
                    .SetProperty(t => t.ReplacedByTokenId, replacement.Id), token)
                .ConfigureAwait(false);

            if (affected != 1)
            {
                return false;
            }

            _db.RefreshTokens.Add(replacement);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<Result<AuthSessionResult>> HandleRefreshTokenReuseAsync(
        RefreshToken existing,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await RevokeTokenFamilyAsync(existing.FamilyId, now, ct).ConfigureAwait(false);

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

    private async Task RevokeSingleTokenAsync(Guid tokenId, DateTimeOffset now, CancellationToken ct)
    {
        if (_db.Database.IsRelational())
        {
            await _db.RefreshTokens
                .Where(t => t.Id == tokenId && t.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAt, now), ct)
                .ConfigureAwait(false);
            return;
        }

        var token = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.Id == tokenId && t.RevokedAt == null, ct)
            .ConfigureAwait(false);
        if (token is not null)
        {
            token.RevokedAt = now;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RevokeTokenFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken ct)
    {
        if (_db.Database.IsRelational())
        {
            await _db.RefreshTokens
                .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAt, now), ct)
                .ConfigureAwait(false);
            return;
        }

        var familyTokens = await _db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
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
    }

    private async Task<AuthSessionResult> IssueNewSessionAsync(
        User user,
        Guid? tenantId,
        string? role,
        Guid? existingFamilyId,
        IReadOnlyList<WorkspaceSummaryDto> workspaces,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var (accessToken, accessExpiresAt) = TokenCryptoHelper.CreateAccessToken(
            _jwtOptions,
            user.Id,
            user.SystemRole,
            tenantId,
            role,
            now);

        var (refreshEntity, rawRefreshToken) = BuildRefreshToken(user.Id, tenantId, existingFamilyId, now);
        _db.RefreshTokens.Add(refreshEntity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        var response = new AuthResponse(
            accessToken,
            accessExpiresAt,
            new UserProfileDto(user.Id, user.Email, user.FullName, user.SystemRole),
            tenantId,
            role,
            workspaces);

        return new AuthSessionResult(response, rawRefreshToken, refreshEntity.ExpiresAt);
    }

    private (RefreshToken Entity, string RawToken) BuildRefreshToken(
        Guid userId,
        Guid? tenantId,
        Guid? existingFamilyId,
        DateTimeOffset now)
    {
        var rawRefreshToken = TokenCryptoHelper.GenerateOpaqueToken();
        var refreshEntity = new RefreshToken
        {
            UserId = userId,
            TenantId = tenantId,
            TokenHash = TokenCryptoHelper.Sha256Hex(rawRefreshToken),
            FamilyId = existingFamilyId ?? Guid.NewGuid(),
            ExpiresAt = now.AddDays(_jwtOptions.RefreshTokenDays),
            CreatedAt = now
        };
        return (refreshEntity, rawRefreshToken);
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

    private sealed class InvitationLookupRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Email { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string TokenHash { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? AcceptedAt { get; set; }
        public Guid? InvitedBy { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public bool TenantIsActive { get; set; }
    }

    private sealed class WorkspaceLookupRow
    {
        public Guid TenantId { get; set; }
        public string TenantName { get; set; } = string.Empty;
        public string TenantSlug { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
    }
}
