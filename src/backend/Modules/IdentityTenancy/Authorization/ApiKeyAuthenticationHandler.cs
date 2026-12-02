using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Authorization;

public static class ApiKeyAuthenticationDefaults
{
    public const string AuthenticationScheme = "ApiKey";
    public const string HeaderName = "X-API-Key";
}

/// <summary>
/// Authenticates external integration requests using the <c>X-API-Key</c> header and binds
/// <see cref="MutableTenantContext"/> exclusively to the key's owning tenant.
/// </summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private const string AuthErrorContextKey = "ApiKeyAuthError";

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var mutableTenantContext = Context.RequestServices.GetRequiredService<MutableTenantContext>();

        if (!Request.Headers.TryGetValue(ApiKeyAuthenticationDefaults.HeaderName, out var headerValues)
            || string.IsNullOrWhiteSpace(headerValues.ToString()))
        {
            mutableTenantContext.Clear();
            Context.Items[AuthErrorContextKey] = ("MISSING_API_KEY", "X-API-Key header is required.");
            return AuthenticateResult.Fail("Missing X-API-Key header.");
        }

        var keyService = Context.RequestServices.GetRequiredService<IApiSyncKeyService>();
        var authResult = await keyService.AuthenticateKeyAsync(headerValues.ToString(), Context.RequestAborted)
            .ConfigureAwait(false);

        if (authResult.IsFailure || authResult.Value is null)
        {
            mutableTenantContext.Clear();
            Context.Items[AuthErrorContextKey] = (
                authResult.ErrorCode ?? "INVALID_API_KEY",
                authResult.ErrorMessage ?? "Invalid API key.");
            return AuthenticateResult.Fail(authResult.ErrorMessage ?? "Invalid API key.");
        }

        var key = authResult.Value;
        mutableTenantContext.SetContext(key.TenantId, null, WorkspaceRoles.Owner, isPlatformAdmin: false);

        var claims = new List<Claim>
        {
            new("tid", key.TenantId.ToString("D")),
            new("role", WorkspaceRoles.Owner),
            new("auth_type", ApiKeyAuthenticationDefaults.AuthenticationScheme),
            new("sync_key_id", key.Id.ToString("D")),
            new("sync_key_name", key.Name),
            new(ClaimTypes.Name, key.Name)
        };

        foreach (var scope in key.Scopes)
        {
            claims.Add(new Claim("sync_scope", scope));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        var (code, message) = Context.Items.TryGetValue(AuthErrorContextKey, out var item)
            && item is ValueTuple<string, string> tuple
            ? tuple
            : ("UNAUTHORIZED", "Valid X-API-Key is required.");

        return Response.WriteAsJsonAsync(new { code, message }, Context.RequestAborted);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Response.WriteAsJsonAsync(
            new { code = "FORBIDDEN_SCOPE", message = "API key lacks the required sync scope." },
            Context.RequestAborted);
    }
}
