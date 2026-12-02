using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Api.Endpoints;

internal static class EndpointResultExtensions
{
    public const string RefreshTokenCookieName = "sme_refresh_token";

    public static IResult ToAuthCookieResult(
        this Result<AuthSessionResult> result,
        HttpContext httpContext,
        bool deleteCookieOnFailure = false)
    {
        if (result.IsFailure || result.Value is null)
        {
            if (deleteCookieOnFailure)
            {
                httpContext.Response.Cookies.Delete(RefreshTokenCookieName, new CookieOptions
                {
                    Path = "/api/v1/auth"
                });
            }

            return result.ToHttpProblem();
        }

        httpContext.Response.AppendRefreshCookie(
            httpContext.Request,
            result.Value.RefreshToken,
            result.Value.RefreshTokenExpiresAt);

        return Results.Ok(result.Value.Response);
    }

    public static IResult ToHttpProblem(this Result result)
    {
        var statusCode = result.ErrorCode switch
        {
            "INVALID_CREDENTIALS" or "INVALID_REFRESH_TOKEN" or "REFRESH_TOKEN_REUSED" or "REFRESH_TOKEN_EXPIRED"
                => StatusCodes.Status401Unauthorized,
            "TENANT_ACCESS_DENIED" or "TENANT_INACTIVE" or "USER_INACTIVE" or "NO_ACTIVE_WORKSPACE" or "MEMBERSHIP_REVOKED"
                => StatusCodes.Status403Forbidden,
            "TENANT_NOT_FOUND" or "MEMBERSHIP_NOT_FOUND" or "INVITATION_NOT_FOUND"
                => StatusCodes.Status404NotFound,
            "TENANT_SLUG_EXISTS" or "INVITATION_ALREADY_ACCEPTED" or "LAST_OWNER_PROTECTED"
                => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest
        };

        return Results.Json(
            new { code = result.ErrorCode, message = result.ErrorMessage },
            statusCode: statusCode);
    }

    public static void AppendRefreshCookie(this HttpResponse response, HttpRequest request, string token, DateTimeOffset expiresAt)
    {
        response.Cookies.Append(RefreshTokenCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/api/v1/auth",
            Expires = expiresAt
        });
    }
}
