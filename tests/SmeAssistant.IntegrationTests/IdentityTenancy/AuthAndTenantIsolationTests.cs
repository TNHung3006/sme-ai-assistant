using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SmeAssistant.Api.Authorization;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;
using Testcontainers.PostgreSql;

namespace SmeAssistant.IntegrationTests.IdentityTenancy;

public sealed class AuthAndTenantIsolationTests
{
    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/backend/SmeAssistant.sln.");
    }

    private static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            return null;
        }

        foreach (var header in setCookies)
        {
            var prefix = cookieName + "=";
            if (header.StartsWith(prefix, StringComparison.Ordinal))
            {
                var end = header.IndexOf(';', prefix.Length);
                return end > 0 ? header[prefix.Length..end] : header[prefix.Length..];
            }
        }

        return null;
    }

    [Fact]
    public async Task PlatformAdmin_ProvisionTenant_CreatesWorkspaceAnd72HourOwnerInvite()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("platform@sme-assistant.local", "AdminPass123!", "Platform Root", SystemRoles.PlatformAdmin);

        using var anonClient = app.CreateClient();
        var unauthResponse = await anonClient.PostAsJsonAsync("/api/v1/admin/tenants", new
        {
            name = "Alpha Corp",
            slug = "alpha-corp",
            plan = "Pro",
            timezone = "Asia/Ho_Chi_Minh",
            currencyCode = "VND",
            replyToEmail = "hello@alpha.vn",
            monthlyTokenQuota = 1_500_000L,
            ownerEmail = "owner@alpha.vn",
            warehousePrMaxQtyLimit = 80
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

        var loginResp = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = admin.Email,
            password = "AdminPass123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        var auth = await loginResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        Assert.False(string.IsNullOrWhiteSpace(auth.AccessToken));
        Assert.Equal(SystemRoles.PlatformAdmin, auth.User.SystemRole);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(auth.AccessToken);
        Assert.Equal(TimeSpan.FromMinutes(15), jwt.ValidTo - jwt.ValidFrom);
        Assert.Equal(admin.Id.ToString("D"), jwt.Claims.First(c => c.Type == "sub").Value);
        Assert.Equal(SystemRoles.PlatformAdmin, jwt.Claims.First(c => c.Type == "sys_role").Value);

        using var adminClient = app.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
        {
            name = "Cong ty TNHH Alpha",
            slug = "alpha-sme",
            plan = "Pro",
            timezone = "Asia/Ho_Chi_Minh",
            currencyCode = "VND",
            replyToEmail = "billing@alpha-sme.vn",
            monthlyTokenQuota = 2_000_000L,
            ownerEmail = "owner@alpha-sme.vn",
            warehousePrMaxQtyLimit = 80
        });
        Assert.Equal(HttpStatusCode.Created, provisionResp.StatusCode);

        var provisioned = await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>();
        Assert.NotNull(provisioned);
        Assert.Equal("alpha-sme", provisioned.Tenant.Slug);
        Assert.Equal("Pro", provisioned.Tenant.Plan);
        Assert.Equal("Asia/Ho_Chi_Minh", provisioned.Tenant.Timezone);
        Assert.Equal("VND", provisioned.Tenant.CurrencyCode);
        Assert.Equal("billing@alpha-sme.vn", provisioned.Tenant.ReplyToEmail);
        Assert.Equal(2_000_000L, provisioned.Tenant.MonthlyTokenQuota);
        Assert.True(provisioned.Tenant.IsActive);

        using var settingsDoc = JsonDocument.Parse(provisioned.Tenant.SettingsJson);
        Assert.Equal(80, settingsDoc.RootElement.GetProperty("warehouse_pr_max_qty_limit").GetInt32());

        Assert.Equal(WorkspaceRoles.Owner, provisioned.OwnerInvitation.Role);
        Assert.Equal("owner@alpha-sme.vn", provisioned.OwnerInvitation.Email);
        Assert.False(string.IsNullOrWhiteSpace(provisioned.OwnerInvitation.InviteToken));

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var invite = await db.TenantInvitations.IgnoreQueryFilters()
                .SingleAsync(i => i.Id == provisioned.OwnerInvitation.Id);

            Assert.Equal(Sha256Hex(provisioned.OwnerInvitation.InviteToken), invite.TokenHash);
            Assert.NotEqual(provisioned.OwnerInvitation.InviteToken, invite.TokenHash);
            Assert.Equal(TimeSpan.FromHours(72), invite.ExpiresAt - invite.CreatedAt);
            Assert.Null(invite.AcceptedAt);
        }

        Assert.Contains(provisioned.Tenant.Id, app.ProvisioningHook.ProvisionedTenantIds);

        var listResp = await adminClient.GetAsync("/api/v1/admin/tenants");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var tenants = await listResp.Content.ReadFromJsonAsync<List<TenantDto>>();
        Assert.NotNull(tenants);
        Assert.Contains(tenants, t => t.Id == provisioned.Tenant.Id);

        var quotaResp = await adminClient.PatchAsJsonAsync(
            $"/api/v1/admin/tenants/{provisioned.Tenant.Id}/quota",
            new { monthlyTokenQuota = 5_000_000L });
        Assert.Equal(HttpStatusCode.OK, quotaResp.StatusCode);

        var hangfireResp = await adminClient.GetAsync("/hangfire");
        Assert.Equal(HttpStatusCode.OK, hangfireResp.StatusCode);
    }

    [Fact]
    public async Task Owner_InviteAndAccept_Respects72HourExpiryAndSwitchTenantReissuesJwt()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");

        var tenantA = await app.ProvisionTenantViaApiAsync(adminToken, "Tenant Alpha", "tenant-alpha", "owner-a@alpha.vn");
        var tenantB = await app.ProvisionTenantViaApiAsync(adminToken, "Tenant Beta", "tenant-beta", "owner-b@beta.vn");

        using var client = app.CreateClient();

        // Owner A accepts 72h invitation
        var acceptOwnerAResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenantA.OwnerInvitation.InviteToken,
            password = "OwnerAPass123!",
            fullName = "Owner Alpha"
        });
        Assert.Equal(HttpStatusCode.OK, acceptOwnerAResp.StatusCode);
        var ownerAAuth = await acceptOwnerAResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(ownerAAuth);
        Assert.Equal(tenantA.Tenant.Id, ownerAAuth.TenantId);
        Assert.Equal(WorkspaceRoles.Owner, ownerAAuth.Role);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var ownerUser = await db.Users.SingleAsync(u => u.Email == "owner-a@alpha.vn");
            Assert.NotEqual("OwnerAPass123!", ownerUser.PasswordHash);
            Assert.StartsWith("$2", ownerUser.PasswordHash, StringComparison.Ordinal);
            Assert.True(BCrypt.Net.BCrypt.Verify("OwnerAPass123!", ownerUser.PasswordHash));
        }

        // Reusing accepted invite must fail
        var reuseInviteResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenantA.OwnerInvitation.InviteToken,
            password = "OwnerAPass123!",
            fullName = "Owner Alpha"
        });
        Assert.False(reuseInviteResp.IsSuccessStatusCode);

        // Owner B accepts invite
        var acceptOwnerBResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenantB.OwnerInvitation.InviteToken,
            password = "OwnerBPass123!",
            fullName = "Owner Beta"
        });
        Assert.Equal(HttpStatusCode.OK, acceptOwnerBResp.StatusCode);
        var ownerBAuth = await acceptOwnerBResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(ownerBAuth);

        // Owner A invites accountant (also testing expired invite after 72h)
        using var ownerAClient = app.CreateClient();
        ownerAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerAAuth.AccessToken);

        var expiredInviteResp = await ownerAClient.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "expired@alpha.vn",
            role = WorkspaceRoles.SalesStaff
        });
        Assert.Equal(HttpStatusCode.Created, expiredInviteResp.StatusCode);
        var expiredInvite = await expiredInviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(expiredInvite);

        // Invite shared accountant to Tenant A
        var inviteAResp = await ownerAClient.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "shared.accountant@sme.vn",
            role = WorkspaceRoles.Accountant
        });
        Assert.Equal(HttpStatusCode.Created, inviteAResp.StatusCode);
        var inviteA = await inviteAResp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(inviteA);

        // Advance clock by 71h 59m -> invite A still valid!
        app.Clock.Advance(TimeSpan.FromHours(71) + TimeSpan.FromMinutes(59));

        var acceptAccountantAResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = inviteA.InviteToken,
            password = "SharedPass123!",
            fullName = "Ke Toan Dich Vu"
        });
        Assert.Equal(HttpStatusCode.OK, acceptAccountantAResp.StatusCode);
        var accountantAuthA = await acceptAccountantAResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(accountantAuthA);
        Assert.Equal(tenantA.Tenant.Id, accountantAuthA.TenantId);
        Assert.Equal(WorkspaceRoles.Accountant, accountantAuthA.Role);

        // Advance past 72 hours -> expiredInvite MUST be rejected!
        app.Clock.Advance(TimeSpan.FromMinutes(2));

        var acceptExpiredResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = expiredInvite.InviteToken,
            password = "SomePass123!",
            fullName = "Expired User"
        });
        Assert.Equal(HttpStatusCode.BadRequest, acceptExpiredResp.StatusCode);

        // Owner B invites same accountant to Tenant B as WarehouseManager
        using var ownerBClient = app.CreateClient();
        var ownerBLogin = await app.LoginAndGetTokenAsync("owner-b@beta.vn", "OwnerBPass123!");
        ownerBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerBLogin);

        var inviteBResp = await ownerBClient.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "shared.accountant@sme.vn",
            role = WorkspaceRoles.WarehouseManager
        });
        Assert.Equal(HttpStatusCode.Created, inviteBResp.StatusCode);
        var inviteB = await inviteBResp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(inviteB);

        var acceptAccountantBResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = inviteB.InviteToken,
            password = "SharedPass123!",
            fullName = "Ke Toan Dich Vu"
        });
        Assert.Equal(HttpStatusCode.OK, acceptAccountantBResp.StatusCode);

        // Re-login to Tenant A and switch to Tenant B via /api/v1/auth/switch-tenant
        var loginTenantAResp = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = "shared.accountant@sme.vn",
            password = "SharedPass123!",
            tenantId = tenantA.Tenant.Id
        });
        Assert.Equal(HttpStatusCode.OK, loginTenantAResp.StatusCode);
        var tenantASession = await loginTenantAResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(tenantASession);
        Assert.Equal(tenantA.Tenant.Id, tenantASession.TenantId);
        Assert.Equal(WorkspaceRoles.Accountant, tenantASession.Role);

        using var accountantClient = app.CreateClient();
        accountantClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tenantASession.AccessToken);

        var switchResp = await accountantClient.PostAsJsonAsync("/api/v1/auth/switch-tenant", new
        {
            tenantId = tenantB.Tenant.Id
        });
        Assert.Equal(HttpStatusCode.OK, switchResp.StatusCode);
        var switched = await switchResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(switched);
        Assert.Equal(tenantB.Tenant.Id, switched.TenantId);
        Assert.Equal(WorkspaceRoles.WarehouseManager, switched.Role);

        var switchedJwt = new JwtSecurityTokenHandler().ReadJwtToken(switched.AccessToken);
        Assert.Equal(tenantB.Tenant.Id.ToString("D"), switchedJwt.Claims.First(c => c.Type == "tid").Value);
        Assert.Equal(WorkspaceRoles.WarehouseManager, switchedJwt.Claims.First(c => c.Type == "role").Value);

        // Cannot switch to a tenant where user is NOT a member
        var tenantC = await app.ProvisionTenantViaApiAsync(
            await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!"),
            "Tenant Gamma",
            "tenant-gamma",
            "owner-c@gamma.vn");

        var unauthorizedSwitch = await accountantClient.PostAsJsonAsync("/api/v1/auth/switch-tenant", new
        {
            tenantId = tenantC.Tenant.Id
        });
        Assert.Equal(HttpStatusCode.Forbidden, unauthorizedSwitch.StatusCode);

        // Cross-tenant isolation: Owner A (with a fresh valid JWT) cannot update/revoke a membership belonging to Tenant B
        var freshOwnerAToken = await app.LoginAndGetTokenAsync("owner-a@alpha.vn", "OwnerAPass123!");
        ownerAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", freshOwnerAToken);

        Guid tenantBOwnerMembershipId;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            tenantBOwnerMembershipId = await db.TenantMemberships
                .IgnoreQueryFilters()
                .Where(m => m.TenantId == tenantB.Tenant.Id)
                .Select(m => m.Id)
                .FirstAsync();
        }

        var crossTenantPatch = await ownerAClient.PatchAsJsonAsync(
            $"/api/v1/workspace/members/{tenantBOwnerMembershipId}/role",
            new { role = WorkspaceRoles.SalesStaff });
        Assert.Equal(HttpStatusCode.NotFound, crossTenantPatch.StatusCode);

        var crossTenantDelete = await ownerAClient.DeleteAsync($"/api/v1/workspace/members/{tenantBOwnerMembershipId}");
        Assert.Equal(HttpStatusCode.NotFound, crossTenantDelete.StatusCode);
    }

    [Fact]
    public async Task RevokedOrDemotedMember_WithUnexpiredJwt_IsRejectedImmediately()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");

        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Acme SME", "acme-sme", "owner1@acme.vn");

        using var client = app.CreateClient();
        var acceptOwner1 = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "Owner1Pass123!",
            fullName = "Owner One"
        });
        Assert.Equal(HttpStatusCode.OK, acceptOwner1.StatusCode);
        var owner1Auth = await acceptOwner1.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(owner1Auth);

        using var owner1Client = app.CreateClient();
        owner1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner1Auth.AccessToken);

        // Invite second Owner and an Accountant
        var inviteOwner2Resp = await owner1Client.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "owner2@acme.vn",
            role = WorkspaceRoles.Owner
        });
        var inviteOwner2 = await inviteOwner2Resp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(inviteOwner2);

        var acceptOwner2 = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = inviteOwner2.InviteToken,
            password = "Owner2Pass123!",
            fullName = "Owner Two"
        });
        var owner2Auth = await acceptOwner2.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(owner2Auth);

        var inviteAccResp = await owner1Client.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "acc@acme.vn",
            role = WorkspaceRoles.Accountant
        });
        var inviteAcc = await inviteAccResp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(inviteAcc);

        var acceptAcc = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = inviteAcc.InviteToken,
            password = "AccPass123!",
            fullName = "Accountant"
        });
        var accAuth = await acceptAcc.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(accAuth);

        // Fetch memberships to get membership IDs
        var membersResp = await owner1Client.GetAsync("/api/v1/workspace/members");
        Assert.Equal(HttpStatusCode.OK, membersResp.StatusCode);
        var members = await membersResp.Content.ReadFromJsonAsync<List<WorkspaceMemberDto>>();
        Assert.NotNull(members);

        var owner2Membership = members.Single(m => m.Email == "owner2@acme.vn");
        var accMembership = members.Single(m => m.Email == "acc@acme.vn");

        // Verify Owner2's unexpired JWT works BEFORE demotion
        using var owner2Client = app.CreateClient();
        owner2Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner2Auth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await owner2Client.GetAsync("/api/v1/workspace/members")).StatusCode);

        // Owner1 demotes Owner2 -> SalesStaff
        var demoteResp = await owner1Client.PatchAsJsonAsync(
            $"/api/v1/workspace/members/{owner2Membership.MembershipId}/role",
            new { role = WorkspaceRoles.SalesStaff });
        Assert.Equal(HttpStatusCode.OK, demoteResp.StatusCode);

        // Owner2's SAME unexpired Owner JWT must be rejected IMMEDIATELY on both OwnerOnly and /auth/me!
        var owner2AfterDemoteMembers = await owner2Client.GetAsync("/api/v1/workspace/members");
        Assert.True(
            owner2AfterDemoteMembers.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 after demotion, got {owner2AfterDemoteMembers.StatusCode}");

        var owner2AfterDemoteMe = await owner2Client.GetAsync("/api/v1/auth/me");
        Assert.True(
            owner2AfterDemoteMe.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 on /me after demotion, got {owner2AfterDemoteMe.StatusCode}");

        // Verify Accountant's unexpired JWT works BEFORE revocation
        using var accClient = app.CreateClient();
        accClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accAuth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await accClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // Owner1 revokes Accountant
        var revokeResp = await owner1Client.DeleteAsync($"/api/v1/workspace/members/{accMembership.MembershipId}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResp.StatusCode);

        // Accountant's SAME unexpired JWT must be rejected IMMEDIATELY
        var accAfterRevoke = await accClient.GetAsync("/api/v1/auth/me");
        Assert.True(
            accAfterRevoke.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 after revocation, got {accAfterRevoke.StatusCode}");

        // Suspending tenant must immediately reject remaining active Owner1's unexpired JWT
        using var adminClient = app.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var suspendResp = await adminClient.PatchAsJsonAsync(
            $"/api/v1/admin/tenants/{tenant.Tenant.Id}/status",
            new { isActive = false });
        Assert.Equal(HttpStatusCode.OK, suspendResp.StatusCode);

        var owner1AfterSuspend = await owner1Client.GetAsync("/api/v1/auth/me");
        Assert.True(
            owner1AfterSuspend.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 after tenant suspension, got {owner1AfterSuspend.StatusCode}");
    }

    [Fact]
    public async Task RefreshToken_RotatesAndRevokesFamilyOnReuse()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");
        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Refresh Co", "refresh-co", "owner@refresh.vn");

        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var acceptResp = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "RefreshPass123!",
            fullName = "Refresh Owner"
        });
        Assert.Equal(HttpStatusCode.OK, acceptResp.StatusCode);

        var setCookieHeader = Assert.Single(acceptResp.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", setCookieHeader, StringComparison.OrdinalIgnoreCase);

        var r1 = ExtractCookieValue(acceptResp, "sme_refresh_token");
        Assert.False(string.IsNullOrWhiteSpace(r1));

        // Verify DB stores hashed token only
        Guid r1Id;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var stored = await db.RefreshTokens.SingleAsync(t => t.TenantId == tenant.Tenant.Id);
            r1Id = stored.Id;
            Assert.Equal(Sha256Hex(r1), stored.TokenHash);
            Assert.NotEqual(r1, stored.TokenHash);
            Assert.Null(stored.RevokedAt);
            Assert.Null(stored.ReplacedByTokenId);
        }

        var acceptPayload = await acceptResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(acceptPayload);

        // Advance past 15-minute access token lifetime -> access token rejected with 401 while 7-day refresh token still rotates
        app.Clock.Advance(TimeSpan.FromMinutes(16));
        using var expiredJwtClient = app.CreateClient();
        expiredJwtClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", acceptPayload.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await expiredJwtClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // First refresh with R1 -> succeeds and rotates to R2
        var refresh1Req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        refresh1Req.Headers.Add("Cookie", $"sme_refresh_token={r1}");
        var refresh1Resp = await client.SendAsync(refresh1Req);
        Assert.Equal(HttpStatusCode.OK, refresh1Resp.StatusCode);

        var r2 = ExtractCookieValue(refresh1Resp, "sme_refresh_token");
        Assert.False(string.IsNullOrWhiteSpace(r2));
        Assert.NotEqual(r1, r2);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var oldToken = await db.RefreshTokens.SingleAsync(t => t.Id == r1Id);
            var newToken = await db.RefreshTokens.SingleAsync(t => t.TokenHash == Sha256Hex(r2));
            Assert.NotNull(oldToken.RevokedAt);
            Assert.Equal(newToken.Id, oldToken.ReplacedByTokenId);
        }

        // Reuse of revoked R1 -> rejected 401 AND revokes entire family
        var reuseReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        reuseReq.Headers.Add("Cookie", $"sme_refresh_token={r1}");
        var reuseResp = await client.SendAsync(reuseReq);
        Assert.Equal(HttpStatusCode.Unauthorized, reuseResp.StatusCode);

        // Subsequent attempt with R2 (same family!) MUST ALSO fail 401 because family was revoked!
        var r2AfterReuseReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        r2AfterReuseReq.Headers.Add("Cookie", $"sme_refresh_token={r2}");
        var r2AfterReuseResp = await client.SendAsync(r2AfterReuseReq);
        Assert.Equal(HttpStatusCode.Unauthorized, r2AfterReuseResp.StatusCode);
    }

    [Fact]
    public async Task RefreshToken_ConcurrentRotationRace_AllowsAtMostOneAndRevokesFamily()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");
        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Race Co", "race-co", "owner@race.vn");

        using var client1 = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var client2 = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var acceptResp = await client1.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "RacePass123!",
            fullName = "Race Owner"
        });
        Assert.Equal(HttpStatusCode.OK, acceptResp.StatusCode);

        var r1 = ExtractCookieValue(acceptResp, "sme_refresh_token");
        Assert.False(string.IsNullOrWhiteSpace(r1));

        Task<HttpResponseMessage> SendRefreshAsync(HttpClient httpClient)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            req.Headers.Add("Cookie", $"sme_refresh_token={r1}");
            return httpClient.SendAsync(req);
        }

        var responses = await Task.WhenAll(SendRefreshAsync(client1), SendRefreshAsync(client2));

        var okResponses = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var unauthorizedResponses = responses.Where(r => r.StatusCode == HttpStatusCode.Unauthorized).ToList();

        Assert.Single(okResponses);
        Assert.Single(unauthorizedResponses);

        var winnerR2 = ExtractCookieValue(okResponses[0], "sme_refresh_token");
        Assert.False(string.IsNullOrWhiteSpace(winnerR2));

        // Because the concurrent loser detected reuse, the entire token family (including winner's R2) is revoked
        var r2Req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        r2Req.Headers.Add("Cookie", $"sme_refresh_token={winnerR2}");
        var r2Resp = await client1.SendAsync(r2Req);
        Assert.Equal(HttpStatusCode.Unauthorized, r2Resp.StatusCode);
    }

    [Fact]
    public async Task WorkspaceMember_LastOwner_CannotBeDemotedOrRevoked()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");
        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Sole Owner Co", "sole-owner-co", "owner1@sole.vn");

        using var client = app.CreateClient();
        var owner1Auth = await (await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "Owner1Pass123!",
            fullName = "Owner One"
        })).Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(owner1Auth);

        using var owner1Client = app.CreateClient();
        owner1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner1Auth.AccessToken);

        var members = await (await owner1Client.GetAsync("/api/v1/workspace/members"))
            .Content.ReadFromJsonAsync<List<WorkspaceMemberDto>>();
        Assert.NotNull(members);
        var owner1Membership = Assert.Single(members);

        // Sole Owner cannot be demoted or revoked -> 409 Conflict
        var demoteSoleResp = await owner1Client.PatchAsJsonAsync(
            $"/api/v1/workspace/members/{owner1Membership.MembershipId}/role",
            new { role = WorkspaceRoles.Accountant });
        Assert.Equal(HttpStatusCode.Conflict, demoteSoleResp.StatusCode);

        var revokeSoleResp = await owner1Client.DeleteAsync($"/api/v1/workspace/members/{owner1Membership.MembershipId}");
        Assert.Equal(HttpStatusCode.Conflict, revokeSoleResp.StatusCode);

        // Add a second active Owner -> demoting the second Owner succeeds, leaving Owner1 protected again
        var inviteOwner2 = await (await owner1Client.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            email = "owner2@sole.vn",
            role = WorkspaceRoles.Owner
        })).Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(inviteOwner2);

        var acceptOwner2 = await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = inviteOwner2.InviteToken,
            password = "Owner2Pass123!",
            fullName = "Owner Two"
        });
        Assert.Equal(HttpStatusCode.OK, acceptOwner2.StatusCode);

        var updatedMembers = await (await owner1Client.GetAsync("/api/v1/workspace/members"))
            .Content.ReadFromJsonAsync<List<WorkspaceMemberDto>>();
        Assert.NotNull(updatedMembers);
        var owner2Membership = updatedMembers.Single(m => m.Email == "owner2@sole.vn");

        var demoteSecondResp = await owner1Client.PatchAsJsonAsync(
            $"/api/v1/workspace/members/{owner2Membership.MembershipId}/role",
            new { role = WorkspaceRoles.Accountant });
        Assert.Equal(HttpStatusCode.OK, demoteSecondResp.StatusCode);

        var revokeSoleAgain = await owner1Client.DeleteAsync($"/api/v1/workspace/members/{owner1Membership.MembershipId}");
        Assert.Equal(HttpStatusCode.Conflict, revokeSoleAgain.StatusCode);
    }

    [Fact]
    public async Task IdentityDbContext_ExecuteInTenantTransactionAsync_ThrowsOnTenantSwitchInsideActiveTransaction()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var tenantContext = new MutableTenantContext();
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite(connection)
            .Options;

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using var db = new IdentityDbContext(options, tenantContext);
        await db.Database.EnsureCreatedAsync();

        tenantContext.SetContext(tenantA, Guid.NewGuid(), WorkspaceRoles.Owner);
        await using var tx = await db.Database.BeginTransactionAsync();

        var sameTenantResult = await db.ExecuteInTenantTransactionAsync(tenantA, _ => Task.FromResult(42));
        Assert.Equal(42, sameTenantResult);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.ExecuteInTenantTransactionAsync(tenantB, _ => Task.FromResult(99)));
    }

    [Fact]
    public async Task FourRolePolicies_AndHangfireDashboardFilter_EnforceStrictRbac()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();
        var admin = await app.SeedUserAsync("admin@platform.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");
        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Policy Co", "policy-co", "owner@policy.vn");

        using var client = app.CreateClient();
        var ownerAuth = await (await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "PolicyPass123!",
            fullName = "Owner"
        })).Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(ownerAuth);

        // Anonymous caller is blocked from Hangfire dashboard (401) and public signup does not exist
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/hangfire")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/auth/register", new { })).StatusCode);

        // Owner is blocked from PlatformAdmin endpoints and Hangfire dashboard
        using var ownerClient = app.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerAuth.AccessToken);

        Assert.Equal(HttpStatusCode.Forbidden, (await ownerClient.GetAsync("/api/v1/admin/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ownerClient.GetAsync("/hangfire")).StatusCode);

        // Spoofed tenantId in invite request body is ignored; uses authenticated Owner's TenantContext
        var otherTenant = await app.ProvisionTenantViaApiAsync(adminToken, "Other Co", "other-co", "owner@other.vn");
        var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new
        {
            tenantId = otherTenant.Tenant.Id,
            email = "sales@policy.vn",
            role = WorkspaceRoles.SalesStaff
        });
        Assert.Equal(HttpStatusCode.Created, inviteResp.StatusCode);
        var createdInvite = await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>();
        Assert.NotNull(createdInvite);
        Assert.Equal(tenant.Tenant.Id, createdInvite.TenantId);

        // SalesStaff is blocked from OwnerOnly endpoints
        var salesAuth = await (await client.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = createdInvite.InviteToken,
            password = "SalesPass123!",
            fullName = "Sales"
        })).Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(salesAuth);

        using var salesClient = app.CreateClient();
        salesClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", salesAuth.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/workspace/members")).StatusCode);

        // Verify AuthorizationService evaluates all 6 PolicyNames accurately
        using var scope = app.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();

        ClaimsPrincipal PrincipalFor(string sysRole, string? workspaceRole)
        {
            var claims = new List<Claim>
            {
                new("sub", Guid.NewGuid().ToString("D")),
                new("sys_role", sysRole)
            };
            if (workspaceRole is not null)
            {
                claims.Add(new("tid", tenant.Tenant.Id.ToString("D")));
                claims.Add(new("role", workspaceRole));
            }
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        }

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.PlatformAdmin, null), PolicyNames.PlatformAdminOnly)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.Owner), PolicyNames.PlatformAdminOnly)).Succeeded);

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.Owner), PolicyNames.OwnerOnly)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.Accountant), PolicyNames.OwnerOnly)).Succeeded);

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.Accountant), PolicyNames.FinanceAccess)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.WarehouseManager), PolicyNames.FinanceAccess)).Succeeded);

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.WarehouseManager), PolicyNames.WarehouseAccess)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.SalesStaff), PolicyNames.WarehouseAccess)).Succeeded);

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.SalesStaff), PolicyNames.SalesAccess)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.Accountant), PolicyNames.SalesAccess)).Succeeded);

        Assert.True((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.User, WorkspaceRoles.SalesStaff), PolicyNames.WorkspaceMember)).Succeeded);
        Assert.False((await authService.AuthorizeAsync(PrincipalFor(SystemRoles.PlatformAdmin, null), PolicyNames.WorkspaceMember)).Succeeded);
    }

    [Fact]
    public async Task IdentityDbContext_GlobalQueryFilter_IsolatesTenants()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var tenantContext = new MutableTenantContext();
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite(connection)
            .Options;

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var userId = Guid.NewGuid();

        await using (var db = new IdentityDbContext(options, tenantContext))
        {
            await db.Database.EnsureCreatedAsync();

            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "A", Slug = "a", ReplyToEmail = "a@a.vn", MonthlyTokenQuota = 1000 },
                new Tenant { Id = tenantB, Name = "B", Slug = "b", ReplyToEmail = "b@b.vn", MonthlyTokenQuota = 1000 });
            db.Users.Add(new User { Id = userId, Email = "u@sme.vn", PasswordHash = "hash", FullName = "U" });
            db.TenantMemberships.AddRange(
                new TenantMembership { TenantId = tenantA, UserId = userId, Role = WorkspaceRoles.Owner },
                new TenantMembership { TenantId = tenantB, UserId = userId, Role = WorkspaceRoles.Accountant });
            db.TenantInvitations.AddRange(
                new TenantInvitation { TenantId = tenantA, Email = "ia@a.vn", Role = WorkspaceRoles.SalesStaff, TokenHash = "ha", ExpiresAt = DateTimeOffset.UtcNow.AddHours(72) },
                new TenantInvitation { TenantId = tenantB, Email = "ib@b.vn", Role = WorkspaceRoles.SalesStaff, TokenHash = "hb", ExpiresAt = DateTimeOffset.UtcNow.AddHours(72) });
            await db.SaveChangesAsync();
        }

        await using (var db = new IdentityDbContext(options, tenantContext))
        {
            tenantContext.SetContext(tenantA, userId, WorkspaceRoles.Owner);
            var membershipsA = await db.TenantMemberships.ToListAsync();
            var invitesA = await db.TenantInvitations.ToListAsync();
            Assert.Single(membershipsA);
            Assert.Equal(tenantA, membershipsA[0].TenantId);
            Assert.Single(invitesA);
            Assert.Equal(tenantA, invitesA[0].TenantId);

            // Switching TenantContext on the same DbContext dynamically updates Global Query Filter
            tenantContext.SetContext(tenantB, userId, WorkspaceRoles.Accountant);
            var membershipsB = await db.TenantMemberships.ToListAsync();
            var invitesB = await db.TenantInvitations.ToListAsync();
            Assert.Single(membershipsB);
            Assert.Equal(tenantB, membershipsB[0].TenantId);
            Assert.Single(invitesB);
            Assert.Equal(tenantB, invitesB[0].TenantId);
        }
    }

    [Fact]
    public void RlsPoliciesScript_EnablesAndForcesRlsOnIdentityTenantScopedTables()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing RLS policies script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);

        foreach (var table in new[] { "tenant_memberships", "tenant_invitations" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+\w+\s+ON\s+{table}\b", RegexOptions.IgnoreCase), sql);
        }

        Assert.Contains("current_setting('app.current_tenant_id'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("::uuid", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BYPASSRLS", sql, StringComparison.OrdinalIgnoreCase);

        foreach (var fnName in new[] { "fn_lookup_invitation_by_token_hash", "fn_list_user_active_workspaces" })
        {
            Assert.Matches(new Regex($@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+{fnName}\b", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"{fnName}[\s\S]*?SECURITY\s+DEFINER[\s\S]*?SET\s+search_path\s*=\s*public,\s*pg_temp", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\s+FUNCTION\s+{fnName}\([^)]*\)\s+FROM\s+PUBLIC[^\n;]*ai_connector[^\n;]*ai_ro_owner[^\n;]*ai_ro_accountant[^\n;]*ai_ro_warehouse[^\n;]*ai_ro_sales\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"GRANT\s+EXECUTE\s+ON\s+FUNCTION\s+{fnName}\([^)]*\)\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
        }
    }

    [Fact]
    public async Task Logout_RevokesRefreshTokenFamily_AndClearsCookie_SoSubsequentRefreshReturns401()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();

        var admin = await app.SeedUserAsync("admin-logout@sme.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        var adminToken = await app.LoginAndGetTokenAsync(admin.Email, "AdminPass123!");
        var tenant = await app.ProvisionTenantViaApiAsync(adminToken, "Logout Corp", "logout-corp", "owner-logout@sme.vn");

        using var anonClient = app.CreateClient();
        var acceptResp = await anonClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = tenant.OwnerInvitation.InviteToken,
            password = "OwnerPass123!",
            fullName = "Logout Owner"
        });
        acceptResp.EnsureSuccessStatusCode();

        var refreshCookie = ExtractCookieValue(acceptResp, "sme_refresh_token");
        Assert.False(string.IsNullOrWhiteSpace(refreshCookie));

        // Call POST /api/v1/auth/logout with the refresh cookie
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout");
        logoutReq.Headers.Add("Cookie", $"sme_refresh_token={refreshCookie}");
        var logoutResp = await anonClient.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);

        // Set-Cookie must clear sme_refresh_token
        Assert.True(logoutResp.Headers.TryGetValues("Set-Cookie", out var logoutSetCookies));
        Assert.Contains(logoutSetCookies, c => c.StartsWith("sme_refresh_token=;", StringComparison.OrdinalIgnoreCase)
            || c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

        // Subsequent POST /api/v1/auth/refresh with old cookie MUST fail with 401
        using var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        refreshReq.Headers.Add("Cookie", $"sme_refresh_token={refreshCookie}");
        var refreshResp = await anonClient.SendAsync(refreshReq);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResp.StatusCode);
    }

    [Fact]
    public async Task ForwardedHeaders_AppliesXForwardedProto_SoRefreshCookieMarksSecureBehindHttpsProxy()
    {
        await using var app = new IdentityTestFactory();
        await app.InitializeAsync();

        var admin = await app.SeedUserAsync("admin-fwd@sme.local", "AdminPass123!", "Admin", SystemRoles.PlatformAdmin);
        using var client = app.CreateClient();

        using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email = admin.Email, password = "AdminPass123!" })
        };
        loginReq.Headers.Add("X-Forwarded-Proto", "https");
        loginReq.Headers.Add("X-Forwarded-For", "203.0.113.42");

        var loginResp = await client.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        Assert.True(loginResp.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var refreshHeader = Assert.Single(setCookies, h => h.StartsWith("sme_refresh_token=", StringComparison.Ordinal));
        Assert.Contains("secure", refreshHeader, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task ForceRls_PreventsCrossTenantReadEvenWithoutWhereClause()
    {
        var root = GetRepoRoot();
        var rolesSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "01_extensions_and_roles.sql"));
        var rlsSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "02_rls_policies.sql"));

        await using var postgres = new PostgreSqlBuilder()
            .WithImage("pgvector/pgvector:pg16")
            .Build();
        await postgres.StartAsync();

        var connString = postgres.GetConnectionString();

        await using (var setupConn = new NpgsqlConnection(connString))
        {
            await setupConn.OpenAsync();
            await using var cmd1 = new NpgsqlCommand(rolesSql, setupConn);
            await cmd1.ExecuteNonQueryAsync();
        }

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var tenantContext = new MutableTenantContext();
        var interceptor = new TenantSessionInterceptor(tenantContext);
        var dbOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connString)
            .AddInterceptors(interceptor)
            .Options;

        await using (var db = new IdentityDbContext(dbOptions, tenantContext))
        {
            await db.Database.EnsureCreatedAsync();

            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Tenant A", Slug = "tenant-a", ReplyToEmail = "a@a.vn", MonthlyTokenQuota = 1000 },
                new Tenant { Id = tenantB, Name = "Tenant B", Slug = "tenant-b", ReplyToEmail = "b@b.vn", MonthlyTokenQuota = 1000 });
            db.Users.AddRange(
                new User { Id = userA, Email = "ua@a.vn", PasswordHash = "h", FullName = "UA" },
                new User { Id = userB, Email = "ub@b.vn", PasswordHash = "h", FullName = "UB" });
            db.TenantMemberships.AddRange(
                new TenantMembership { TenantId = tenantA, UserId = userA, Role = WorkspaceRoles.Owner },
                new TenantMembership { TenantId = tenantB, UserId = userB, Role = WorkspaceRoles.Owner });
            db.TenantInvitations.AddRange(
                new TenantInvitation { TenantId = tenantA, Email = "ia@a.vn", Role = WorkspaceRoles.Accountant, TokenHash = "ha", ExpiresAt = DateTimeOffset.UtcNow.AddHours(72) },
                new TenantInvitation { TenantId = tenantB, Email = "ib@b.vn", Role = WorkspaceRoles.Accountant, TokenHash = "hb", ExpiresAt = DateTimeOffset.UtcNow.AddHours(72) });
            await db.SaveChangesAsync();
        }

        var erpOptions = new DbContextOptionsBuilder<ErpDbContext>()
            .UseNpgsql(connString)
            .AddInterceptors(interceptor)
            .Options;
        await using (var erpDb = new ErpDbContext(erpOptions, tenantContext))
        {
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        var anomalyOptions = new DbContextOptionsBuilder<AnomalyAutomationDbContext>()
            .UseNpgsql(connString)
            .AddInterceptors(interceptor)
            .Options;
        await using (var anomalyDb = new AnomalyAutomationDbContext(anomalyOptions, tenantContext))
        {
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var rlsConn = new NpgsqlConnection(connString))
        {
            await rlsConn.OpenAsync();
            await using var cmd2 = new NpgsqlCommand(rlsSql, rlsConn);
            await cmd2.ExecuteNonQueryAsync();
        }

        // Verify FORCE RLS under non-superuser app_rw_role WITHOUT any WHERE clause
        await using var testConn = new NpgsqlConnection(connString);
        await testConn.OpenAsync();

        // Tenant A context
        await using (var txA = await testConn.BeginTransactionAsync())
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE app_rw_role;", testConn, txA))
            {
                await setRole.ExecuteNonQueryAsync();
            }

            tenantContext.SetContext(tenantA, userA, WorkspaceRoles.Owner);
            await interceptor.TransactionStartedAsync(testConn, null!, txA);

            await using (var queryCmd = new NpgsqlCommand("SELECT tenant_id FROM tenant_memberships;", testConn, txA))
            await using (var reader = await queryCmd.ExecuteReaderAsync())
            {
                var returnedTenants = new List<Guid>();
                while (await reader.ReadAsync())
                {
                    returnedTenants.Add(reader.GetGuid(0));
                }

                Assert.Equal(new[] { tenantA }, returnedTenants);
            }

            await using (var invCmd = new NpgsqlCommand("SELECT tenant_id FROM tenant_invitations;", testConn, txA))
            await using (var invReader = await invCmd.ExecuteReaderAsync())
            {
                var returnedTenants = new List<Guid>();
                while (await invReader.ReadAsync())
                {
                    returnedTenants.Add(invReader.GetGuid(0));
                }

                Assert.Equal(new[] { tenantA }, returnedTenants);
            }

            await txA.CommitAsync();
        }

        // Unset app.current_tenant_id -> returns 0 rows safely
        await using (var txNone = await testConn.BeginTransactionAsync())
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE app_rw_role;", testConn, txNone))
            {
                await setRole.ExecuteNonQueryAsync();
            }

            await using (var queryCmd = new NpgsqlCommand("SELECT COUNT(*) FROM tenant_memberships;", testConn, txNone))
            {
                var count = (long)(await queryCmd.ExecuteScalarAsync())!;
                Assert.Equal(0L, count);
            }

            await txNone.CommitAsync();
        }

        // Verify live AuthService + TenantContextMiddleware under non-superuser app_rw_role with FORCE RLS
        await using (var rolePassCmd = new NpgsqlCommand("ALTER ROLE app_rw_role WITH PASSWORD 'app_rw_test_pass';", testConn))
        {
            await rolePassCmd.ExecuteNonQueryAsync();
        }

        var appRwConnString = new NpgsqlConnectionStringBuilder(connString)
        {
            Username = "app_rw_role",
            Password = "app_rw_test_pass"
        }.ConnectionString;

        await using var pgApp = new PostgresIdentityTestFactory(appRwConnString);
        var pgAdmin = await pgApp.SeedUserAsync("pgadmin@platform.local", "AdminPass123!", "PG Admin", SystemRoles.PlatformAdmin);
        var pgAdminToken = await pgApp.LoginAndGetTokenAsync(pgAdmin.Email, "AdminPass123!");
        var pgTenant1 = await pgApp.ProvisionTenantViaApiAsync(pgAdminToken, "PG Co 1", "pg-co-1", "multi@pg.vn");
        var pgTenant2 = await pgApp.ProvisionTenantViaApiAsync(pgAdminToken, "PG Co 2", "pg-co-2", "multi@pg.vn");

        using var pgClient = pgApp.CreateClient();
        var pgAccept1 = await pgClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = pgTenant1.OwnerInvitation.InviteToken,
            password = "PgUserPass123!",
            fullName = "PG Multi Owner"
        });
        Assert.Equal(HttpStatusCode.OK, pgAccept1.StatusCode);

        var pgAccept2 = await pgClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
        {
            token = pgTenant2.OwnerInvitation.InviteToken,
            password = "PgUserPass123!",
            fullName = "PG Multi Owner"
        });
        Assert.Equal(HttpStatusCode.OK, pgAccept2.StatusCode);

        // Login WITHOUT tenantId as app_rw_role -> returns session + all active workspaces
        var pgLoginResp = await pgClient.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = "multi@pg.vn",
            password = "PgUserPass123!"
        });
        Assert.Equal(HttpStatusCode.OK, pgLoginResp.StatusCode);
        var pgLoginAuth = await pgLoginResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(pgLoginAuth);
        Assert.Equal(2, pgLoginAuth.Workspaces.Count);

        // /api/v1/auth/me under TenantContextMiddleware + app_rw_role sees ALL active workspaces
        using var pgUserClient = pgApp.CreateClient();
        pgUserClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pgLoginAuth.AccessToken);
        var pgMeResp = await pgUserClient.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, pgMeResp.StatusCode);
        var pgMe = await pgMeResp.Content.ReadFromJsonAsync<CurrentUserResponse>();
        Assert.NotNull(pgMe);
        Assert.Equal(2, pgMe.Workspaces.Count);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class RecordingTenantProvisioningHook : ITenantProvisioningHook
    {
        public List<Guid> ProvisionedTenantIds { get; } = [];

        public Task OnTenantProvisionedAsync(TenantProvisionedContext context, CancellationToken ct = default)
        {
            ProvisionedTenantIds.Add(context.Tenant.Id);
            return Task.CompletedTask;
        }
    }

    private abstract class IdentityWebFactoryBase : WebApplicationFactory<Program>
    {
        public async Task<User> SeedUserAsync(string email, string password, string fullName, string systemRole)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = new User
            {
                Email = email.Trim().ToLowerInvariant(),
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                FullName = fullName,
                SystemRole = systemRole,
                IsActive = true
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user;
        }

        public async Task<string> LoginAndGetTokenAsync(string email, string password, Guid? tenantId = null)
        {
            using var client = CreateClient();
            var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email,
                password,
                tenantId
            });
            resp.EnsureSuccessStatusCode();
            var payload = await resp.Content.ReadFromJsonAsync<AuthResponse>();
            return payload!.AccessToken;
        }

        public async Task<ProvisionTenantResponse> ProvisionTenantViaApiAsync(
            string adminToken,
            string name,
            string slug,
            string ownerEmail)
        {
            using var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            var resp = await client.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Starter",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply-{slug}@sme.vn",
                monthlyTokenQuota = 1_000_000L,
                ownerEmail,
                warehousePrMaxQtyLimit = 50
            });
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<ProvisionTenantResponse>())!;
        }
    }

    private sealed class IdentityTestFactory : IdentityWebFactoryBase
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_identity_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;

        public IdentityTestFactory()
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
        }

        public TestTimeProvider Clock { get; } = new();
        public RecordingTenantProvisioningHook ProvisioningHook { get; } = new();

        public async Task InitializeAsync()
        {
            await using var setupConn = new SqliteConnection(_connectionString);
            await setupConn.OpenAsync();
            await using (var walCmd = setupConn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();

            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var ragDb = scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>();
            await ragDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Hangfire:EnableServer"] = "false",
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<ITenantProvisioningHook>(ProvisioningHook);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }

    private sealed class PostgresIdentityTestFactory : IdentityWebFactoryBase
    {
        private readonly string _connectionString;

        public PostgresIdentityTestFactory(string connectionString)
        {
            _connectionString = connectionString;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Npgsql",
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Hangfire:EnableServer"] = "false",
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                });
            });
        }
    }
}
