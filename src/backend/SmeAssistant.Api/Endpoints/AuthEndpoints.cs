using SmeAssistant.Api.Extensions;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth");

        group.MapPost("/login", async (
            LoginRequest request,
            IAuthService authService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var result = await authService.LoginAsync(request, ct).ConfigureAwait(false);
            return result.ToAuthCookieResult(httpContext);
        }).AllowAnonymous()
          .RequireRateLimiting(RateLimitingPolicies.AuthLimit);

        group.MapPost("/refresh", async (
            IAuthService authService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!httpContext.Request.Cookies.TryGetValue(EndpointResultExtensions.RefreshTokenCookieName, out var refreshToken)
                || string.IsNullOrWhiteSpace(refreshToken))
            {
                return Results.Json(
                    new { code = "INVALID_REFRESH_TOKEN", message = "Refresh token cookie is missing." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var result = await authService.RefreshAsync(refreshToken, ct).ConfigureAwait(false);
            return result.ToAuthCookieResult(httpContext, deleteCookieOnFailure: true);
        }).AllowAnonymous()
          .RequireRateLimiting(RateLimitingPolicies.AuthLimit);

        group.MapPost("/logout", async (
            IAuthService authService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            httpContext.Request.Cookies.TryGetValue(EndpointResultExtensions.RefreshTokenCookieName, out var refreshToken);
            await authService.LogoutAsync(refreshToken, ct).ConfigureAwait(false);
            httpContext.Response.DeleteRefreshCookie(httpContext.Request);
            return Results.NoContent();
        }).AllowAnonymous();

        group.MapPost("/switch-tenant", async (
            SwitchTenantRequest request,
            ITenantContext tenantContext,
            IAuthService authService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!tenantContext.UserId.HasValue)
            {
                return Results.Unauthorized();
            }

            var result = await authService.SwitchTenantAsync(tenantContext.UserId.Value, request.TenantId, ct)
                .ConfigureAwait(false);
            return result.ToAuthCookieResult(httpContext);
        }).RequireAuthorization();

        group.MapPost("/accept-invitation", async (
            AcceptInvitationRequest request,
            IAuthService authService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var result = await authService.AcceptInvitationAsync(request, ct).ConfigureAwait(false);
            return result.ToAuthCookieResult(httpContext);
        }).AllowAnonymous()
          .RequireRateLimiting(RateLimitingPolicies.AuthLimit);

        group.MapGet("/me", async (
            ITenantContext tenantContext,
            IAuthService authService,
            CancellationToken ct) =>
        {
            if (!tenantContext.UserId.HasValue)
            {
                return Results.Unauthorized();
            }

            var result = await authService.GetCurrentSessionAsync(tenantContext.UserId.Value, tenantContext.TenantId, ct)
                .ConfigureAwait(false);
            return result.IsFailure || result.Value is null
                ? result.ToHttpProblem()
                : Results.Ok(result.Value);
        }).RequireAuthorization();

        return app;
    }
}
