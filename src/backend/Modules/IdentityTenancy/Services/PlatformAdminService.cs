using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

public interface IPlatformAdminService
{
    Task<Result<ProvisionTenantResponse>> ProvisionTenantAsync(ProvisionTenantRequest request, CancellationToken ct = default);
    Task<Result<TenantDto>> UpdateTenantQuotaAsync(Guid tenantId, long monthlyTokenQuota, CancellationToken ct = default);
    Task<Result<TenantDto>> SetTenantActiveAsync(Guid tenantId, bool isActive, CancellationToken ct = default);
    Task<IReadOnlyList<TenantDto>> ListTenantsAsync(CancellationToken ct = default);
}

public sealed class PlatformAdminService : IPlatformAdminService
{
    private const int DefaultWarehousePrMaxQtyLimit = 50;

    private readonly IdentityDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IQuotaService _quotaService;
    private readonly IAuditWriter _auditWriter;
    private readonly IEnumerable<ITenantProvisioningHook> _provisioningHooks;

    public PlatformAdminService(
        IdentityDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IQuotaService quotaService,
        IAuditWriter auditWriter,
        IEnumerable<ITenantProvisioningHook> provisioningHooks)
    {
        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _quotaService = quotaService;
        _auditWriter = auditWriter;
        _provisioningHooks = provisioningHooks;
    }

    public async Task<Result<ProvisionTenantResponse>> ProvisionTenantAsync(ProvisionTenantRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Result<ProvisionTenantResponse>.Failure("INVALID_TENANT_NAME", "Tenant name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Slug))
        {
            return Result<ProvisionTenantResponse>.Failure("INVALID_TENANT_SLUG", "Tenant slug is required.");
        }

        if (string.IsNullOrWhiteSpace(request.OwnerEmail))
        {
            return Result<ProvisionTenantResponse>.Failure("INVALID_OWNER_EMAIL", "Initial Owner email is required.");
        }

        if (request.MonthlyTokenQuota <= 0)
        {
            return Result<ProvisionTenantResponse>.Failure("INVALID_QUOTA", "Monthly token quota must be positive.");
        }

        var normalizedSlug = request.Slug.Trim().ToLowerInvariant();
        var slugExists = await _db.Tenants
            .AnyAsync(t => t.Slug == normalizedSlug, ct)
            .ConfigureAwait(false);
        if (slugExists)
        {
            return Result<ProvisionTenantResponse>.Failure("TENANT_SLUG_EXISTS", $"Tenant slug '{normalizedSlug}' is already taken.");
        }

        string settingsJson;
        try
        {
            settingsJson = BuildSettingsJson(request.SettingsJson, request.WarehousePrMaxQtyLimit);
        }
        catch (JsonException)
        {
            return Result<ProvisionTenantResponse>.Failure("INVALID_SETTINGS_JSON", "SettingsJson must be a valid JSON object.");
        }

        var now = _timeProvider.GetUtcNow();
        var normalizedOwnerEmail = TokenCryptoHelper.NormalizeEmail(request.OwnerEmail);
        var replyToEmail = string.IsNullOrWhiteSpace(request.ReplyToEmail)
            ? normalizedOwnerEmail
            : TokenCryptoHelper.NormalizeEmail(request.ReplyToEmail);

        var tenant = new Tenant
        {
            Name = request.Name.Trim(),
            Slug = normalizedSlug,
            Plan = string.IsNullOrWhiteSpace(request.Plan) ? "Starter" : request.Plan.Trim(),
            Timezone = string.IsNullOrWhiteSpace(request.Timezone) ? "Asia/Ho_Chi_Minh" : request.Timezone.Trim(),
            CurrencyCode = string.IsNullOrWhiteSpace(request.CurrencyCode) ? "VND" : request.CurrencyCode.Trim().ToUpperInvariant(),
            ReplyToEmail = replyToEmail,
            MonthlyTokenQuota = request.MonthlyTokenQuota,
            SettingsJson = settingsJson,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        var rawInviteToken = TokenCryptoHelper.GenerateOpaqueToken();
        var ownerInvitation = new TenantInvitation
        {
            TenantId = tenant.Id,
            Email = normalizedOwnerEmail,
            Role = WorkspaceRoles.Owner,
            TokenHash = TokenCryptoHelper.Sha256Hex(rawInviteToken),
            ExpiresAt = now.AddHours(72),
            InvitedBy = _tenantContext.UserId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _db.ExecuteInTenantTransactionAsync(tenant.Id, async token =>
        {
            _db.Tenants.Add(tenant);
            _db.TenantInvitations.Add(ownerInvitation);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        var hookContext = new TenantProvisionedContext(tenant, _tenantContext.UserId);
        foreach (var hook in _provisioningHooks)
        {
            await hook.OnTenantProvisionedAsync(hookContext, ct).ConfigureAwait(false);
        }

        await _auditWriter.WriteAsync(new AuditEntry(
            tenant.Id,
            _tenantContext.UserId,
            "PlatformAdmin",
            "Tenant.Provisioned",
            "Tenant",
            tenant.Id.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new { tenant.Id, tenant.Slug, tenant.Plan, tenant.MonthlyTokenQuota }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<ProvisionTenantResponse>.Success(new ProvisionTenantResponse(
            MapTenant(tenant),
            new OwnerInvitationDto(
                ownerInvitation.Id,
                ownerInvitation.Email,
                ownerInvitation.Role,
                ownerInvitation.ExpiresAt,
                rawInviteToken)));
    }

    public async Task<Result<TenantDto>> UpdateTenantQuotaAsync(Guid tenantId, long monthlyTokenQuota, CancellationToken ct = default)
    {
        if (monthlyTokenQuota <= 0)
        {
            return Result<TenantDto>.Failure("INVALID_QUOTA", "Monthly token quota must be positive.");
        }

        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false);
        if (tenant is null)
        {
            return Result<TenantDto>.Failure("TENANT_NOT_FOUND", "Tenant workspace was not found.");
        }

        var previousQuota = tenant.MonthlyTokenQuota;
        var now = _timeProvider.GetUtcNow();
        tenant.MonthlyTokenQuota = monthlyTokenQuota;
        tenant.UpdatedAt = now;

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await _quotaService.ResumePausedDocumentsAsync(tenantId, ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            "PlatformAdmin",
            "Tenant.QuotaUpdated",
            "Tenant",
            tenantId.ToString("D"),
            PayloadBeforeJson: JsonSerializer.Serialize(new { monthlyTokenQuota = previousQuota }),
            PayloadAfterJson: JsonSerializer.Serialize(new { monthlyTokenQuota }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<TenantDto>.Success(MapTenant(tenant));
    }

    public async Task<Result<TenantDto>> SetTenantActiveAsync(Guid tenantId, bool isActive, CancellationToken ct = default)
    {
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false);
        if (tenant is null)
        {
            return Result<TenantDto>.Failure("TENANT_NOT_FOUND", "Tenant workspace was not found.");
        }

        var previousState = tenant.IsActive;
        var now = _timeProvider.GetUtcNow();
        tenant.IsActive = isActive;
        tenant.UpdatedAt = now;

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            "PlatformAdmin",
            "Tenant.StatusUpdated",
            "Tenant",
            tenantId.ToString("D"),
            PayloadBeforeJson: JsonSerializer.Serialize(new { isActive = previousState }),
            PayloadAfterJson: JsonSerializer.Serialize(new { isActive }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<TenantDto>.Success(MapTenant(tenant));
    }

    public async Task<IReadOnlyList<TenantDto>> ListTenantsAsync(CancellationToken ct = default)
    {
        return await _db.Tenants
            .AsNoTracking()
            .OrderBy(t => t.CreatedAt)
            .Select(t => MapTenant(t))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    private static string BuildSettingsJson(string? settingsJson, int? warehousePrMaxQtyLimit)
    {
        JsonObject obj;
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            obj = new JsonObject();
        }
        else
        {
            var node = JsonNode.Parse(settingsJson);
            if (node is not JsonObject parsed)
            {
                throw new JsonException("Expected JSON object.");
            }

            obj = parsed;
        }

        if (warehousePrMaxQtyLimit.HasValue)
        {
            obj["warehouse_pr_max_qty_limit"] = warehousePrMaxQtyLimit.Value;
        }
        else if (!obj.ContainsKey("warehouse_pr_max_qty_limit"))
        {
            obj["warehouse_pr_max_qty_limit"] = DefaultWarehousePrMaxQtyLimit;
        }

        return obj.ToJsonString();
    }

    private static TenantDto MapTenant(Tenant t) => new(
        t.Id,
        t.Name,
        t.Slug,
        t.Plan,
        t.Timezone,
        t.CurrencyCode,
        t.ReplyToEmail,
        t.MonthlyTokenQuota,
        t.SettingsJson,
        t.IsActive,
        t.CreatedAt,
        t.UpdatedAt);
}
