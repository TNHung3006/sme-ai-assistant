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
                httpContext.Response.DeleteRefreshCookie(httpContext.Request);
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
                or "INVALID_API_KEY" or "API_KEY_REVOKED" or "API_KEY_EXPIRED" or "MISSING_API_KEY"
                => StatusCodes.Status401Unauthorized,
            "TENANT_ACCESS_DENIED" or "TENANT_INACTIVE" or "USER_INACTIVE" or "NO_ACTIVE_WORKSPACE" or "MEMBERSHIP_REVOKED"
                or "TENANT_CONTEXT_MISSING" or "FORBIDDEN_ROLE" or "FORBIDDEN_SCOPE" or "COST_PRICE_FORBIDDEN" or "UNIT_COST_FORBIDDEN"
                or "DOCUMENT_ACCESS_DENIED" or "ACCESS_LEVEL_FORBIDDEN" or "APPROVAL_ESCALATED_TO_OWNER" or "FORBIDDEN"
                => StatusCodes.Status403Forbidden,
            "TENANT_NOT_FOUND" or "MEMBERSHIP_NOT_FOUND" or "INVITATION_NOT_FOUND" or "API_KEY_NOT_FOUND"
                or "PRODUCT_NOT_FOUND" or "WAREHOUSE_NOT_FOUND" or "CUSTOMER_NOT_FOUND" or "SUPPLIER_NOT_FOUND" or "CONTRACT_NOT_FOUND"
                or "ORDER_NOT_FOUND" or "INVOICE_NOT_FOUND" or "PURCHASE_REQUEST_NOT_FOUND" or "GOODS_RECEIPT_NOT_FOUND"
                or "IMPORT_JOB_NOT_FOUND" or "DOCUMENT_NOT_FOUND" or "VERSION_GROUP_NOT_FOUND"
                or "CHAT_SESSION_NOT_FOUND" or "PROPOSAL_NOT_FOUND"
                or "ANOMALY_NOT_FOUND" or "ANOMALY_RULE_NOT_FOUND"
                => StatusCodes.Status404NotFound,
            "QUOTA_EXHAUSTED"
                => StatusCodes.Status429TooManyRequests,
            "TENANT_SLUG_EXISTS" or "INVITATION_ALREADY_ACCEPTED" or "LAST_OWNER_PROTECTED"
                or "PRODUCT_SKU_EXISTS" or "PRODUCT_IN_USE" or "WAREHOUSE_CODE_EXISTS" or "WAREHOUSE_IN_USE"
                or "DEFAULT_WAREHOUSE_PROTECTED" or "CUSTOMER_CODE_EXISTS" or "SUPPLIER_CODE_EXISTS"
                or "CONTRACT_NO_EXISTS" or "INSUFFICIENT_STOCK"
                or "ORDER_NO_EXISTS" or "INVALID_ORDER_STATUS" or "ORDER_ORIGIN_CONFLICT"
                or "INVOICE_NO_EXISTS" or "INVOICE_ORIGIN_CONFLICT" or "INVOICE_ALREADY_PAID" or "INVOICE_CANCELLED"
                or "PAYMENT_EXCEEDS_BALANCE" or "PURCHASE_REQUEST_NO_EXISTS" or "INVALID_PR_STATUS"
                or "GOODS_RECEIPT_NO_EXISTS" or "OVER_RECEIPT_NOT_ALLOWED" or "INVALID_IMPORT_STATUS"
                or "PROPOSAL_ALREADY_PROCESSED" or "PROPOSAL_EXPIRED" or "PROPOSAL_NOT_RETRYABLE"
                => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest
        };

        return Results.Json(
            new { code = result.ErrorCode, message = result.ErrorMessage },
            statusCode: statusCode);
    }

    public static IResult ToOkOrProblem<T>(this Result<T> result)
        => result.IsFailure || result.Value is null
            ? result.ToHttpProblem()
            : Results.Ok((object)result.Value);

    public static IResult ToOkObjectListOrProblem<T>(this Result<IReadOnlyList<T>> result)
        => result.IsFailure || result.Value is null
            ? result.ToHttpProblem()
            : Results.Ok(ToObjectList(result.Value));

    public static List<object> ToObjectList<T>(IEnumerable<T> items)
        => items.Select(item => (object)item!).ToList();

    public static IResult ToCreatedOrProblem<T>(this Result<T> result, Func<T, string> locationFactory)
        => result.IsFailure || result.Value is null
            ? result.ToHttpProblem()
            : Results.Created(locationFactory(result.Value), (object)result.Value);

    public static IResult ToNoContentOrProblem(this Result result)
        => result.IsFailure ? result.ToHttpProblem() : Results.NoContent();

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

    public static void DeleteRefreshCookie(this HttpResponse response, HttpRequest request)
    {
        response.Cookies.Delete(RefreshTokenCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/api/v1/auth"
        });
    }
}
