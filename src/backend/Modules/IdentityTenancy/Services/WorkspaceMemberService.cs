using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

public interface IWorkspaceMemberService
{
    Task<Result<InviteMemberResponse>> InviteMemberAsync(Guid tenantId, string email, string role, CancellationToken ct = default);
    Task<Result<WorkspaceMemberDto>> UpdateMemberRoleAsync(Guid tenantId, Guid membershipId, string newRole, CancellationToken ct = default);
    Task<Result> RevokeMemberAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkspaceMemberDto>> ListMembersAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed class WorkspaceMemberService : IWorkspaceMemberService
{
    private readonly IdentityDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public WorkspaceMemberService(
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

    public async Task<Result<InviteMemberResponse>> InviteMemberAsync(
        Guid tenantId,
        string email,
        string role,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return Result<InviteMemberResponse>.Failure("INVALID_EMAIL", "Invitation email is required.");
        }

        if (!TokenCryptoHelper.IsValidWorkspaceRole(role))
        {
            return Result<InviteMemberResponse>.Failure("INVALID_ROLE", $"Workspace role '{role}' is invalid.");
        }

        var tenant = await _db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            .ConfigureAwait(false);

        if (tenant is null || !tenant.IsActive)
        {
            return Result<InviteMemberResponse>.Failure("TENANT_INACTIVE", "Workspace tenant is missing or inactive.");
        }

        var now = _timeProvider.GetUtcNow();
        var rawToken = TokenCryptoHelper.GenerateOpaqueToken();
        var invitation = new TenantInvitation
        {
            TenantId = tenantId,
            Email = TokenCryptoHelper.NormalizeEmail(email),
            Role = role,
            TokenHash = TokenCryptoHelper.Sha256Hex(rawToken),
            ExpiresAt = now.AddHours(72),
            InvitedBy = _tenantContext.UserId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            _db.TenantInvitations.Add(invitation);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            "Human",
            "Workspace.MemberInvited",
            "TenantInvitation",
            invitation.Id.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new { invitation.Email, invitation.Role }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<InviteMemberResponse>.Success(new InviteMemberResponse(
            invitation.Id,
            tenantId,
            invitation.Email,
            invitation.Role,
            invitation.ExpiresAt,
            rawToken));
    }

    public async Task<Result<WorkspaceMemberDto>> UpdateMemberRoleAsync(
        Guid tenantId,
        Guid membershipId,
        string newRole,
        CancellationToken ct = default)
    {
        if (!TokenCryptoHelper.IsValidWorkspaceRole(newRole))
        {
            return Result<WorkspaceMemberDto>.Failure("INVALID_ROLE", $"Workspace role '{newRole}' is invalid.");
        }

        return await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var membership = await _db.TenantMemberships
                .Include(m => m.User)
                .FirstOrDefaultAsync(m => m.Id == membershipId && m.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (membership is null)
            {
                return Result<WorkspaceMemberDto>.Failure("MEMBERSHIP_NOT_FOUND", "Workspace membership was not found.");
            }

            if (!string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal))
            {
                return Result<WorkspaceMemberDto>.Failure("MEMBERSHIP_REVOKED", "Cannot change role for a revoked member.");
            }

            if (string.Equals(membership.Role, WorkspaceRoles.Owner, StringComparison.Ordinal)
                && !string.Equals(newRole, WorkspaceRoles.Owner, StringComparison.Ordinal)
                && !await HasOtherActiveOwnerAsync(tenantId, membership.Id, token).ConfigureAwait(false))
            {
                return Result<WorkspaceMemberDto>.Failure(
                    "LAST_OWNER_PROTECTED",
                    "Cannot demote the last active workspace Owner.");
            }

            var previousRole = membership.Role;
            var now = _timeProvider.GetUtcNow();
            membership.Role = newRole;
            membership.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                _tenantContext.UserId,
                "Human",
                "Workspace.MemberRoleUpdated",
                "TenantMembership",
                membership.Id.ToString("D"),
                PayloadBeforeJson: JsonSerializer.Serialize(new { role = previousRole }),
                PayloadAfterJson: JsonSerializer.Serialize(new { role = newRole }),
                OccurredAt: now), token).ConfigureAwait(false);

            return Result<WorkspaceMemberDto>.Success(MapMember(membership));
        }, ct).ConfigureAwait(false);
    }

    public async Task<Result> RevokeMemberAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default)
    {
        return await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var membership = await _db.TenantMemberships
                .FirstOrDefaultAsync(m => m.Id == membershipId && m.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (membership is null)
            {
                return Result.Failure("MEMBERSHIP_NOT_FOUND", "Workspace membership was not found.");
            }

            if (string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal)
                && string.Equals(membership.Role, WorkspaceRoles.Owner, StringComparison.Ordinal)
                && !await HasOtherActiveOwnerAsync(tenantId, membership.Id, token).ConfigureAwait(false))
            {
                return Result.Failure(
                    "LAST_OWNER_PROTECTED",
                    "Cannot revoke the last active workspace Owner.");
            }

            var now = _timeProvider.GetUtcNow();
            membership.Status = MembershipStatus.Revoked;
            membership.UpdatedAt = now;

            var activeTokens = await _db.RefreshTokens
                .Where(t => t.UserId == membership.UserId && t.TenantId == tenantId && t.RevokedAt == null)
                .ToListAsync(token)
                .ConfigureAwait(false);

            foreach (var rt in activeTokens)
            {
                rt.RevokedAt = now;
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                _tenantContext.UserId,
                "Human",
                "Workspace.MemberRevoked",
                "TenantMembership",
                membership.Id.ToString("D"),
                OccurredAt: now), token).ConfigureAwait(false);

            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkspaceMemberDto>> ListMembersAsync(Guid tenantId, CancellationToken ct = default)
    {
        return await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            return await _db.TenantMemberships
                .AsNoTracking()
                .Include(m => m.User)
                .Where(m => m.TenantId == tenantId)
                .OrderBy(m => m.CreatedAt)
                .Select(m => new WorkspaceMemberDto(
                    m.Id,
                    m.TenantId,
                    m.UserId,
                    m.User != null ? m.User.Email : string.Empty,
                    m.User != null ? m.User.FullName : string.Empty,
                    m.Role,
                    m.Status,
                    m.CreatedAt))
                .ToListAsync(token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private Task<bool> HasOtherActiveOwnerAsync(Guid tenantId, Guid excludedMembershipId, CancellationToken ct)
    {
        return _db.TenantMemberships.AnyAsync(
            m => m.TenantId == tenantId
                && m.Id != excludedMembershipId
                && m.Role == WorkspaceRoles.Owner
                && m.Status == MembershipStatus.Active,
            ct);
    }

    private static WorkspaceMemberDto MapMember(TenantMembership m) => new(
        m.Id,
        m.TenantId,
        m.UserId,
        m.User?.Email ?? string.Empty,
        m.User?.FullName ?? string.Empty,
        m.Role,
        m.Status,
        m.CreatedAt);
}
