using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Extensions;

public static class RateLimitingPolicies
{
    public const string AiCopilotLimit = "AiCopilotLimit";
    public const string DocumentUploadLimit = "DocumentUploadLimit";
    public const string AuthLimit = "AuthLimit";
}

/// <summary>
/// Configuration for ASP.NET Core per-endpoint rate limiting.
/// Currently operates in single-replica mode using per-instance in-process
/// <see cref="SlidingWindowRateLimiter"/> instances; multi-replica deployments
/// require plugging in a distributed Redis-backed rate limiter store.
/// </summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; set; } = true;
    public int CopilotPermitLimit { get; set; } = 20;
    public int CopilotWindowSeconds { get; set; } = 60;
    public int CopilotSegmentsPerWindow { get; set; } = 4;

    public int UploadPermitLimit { get; set; } = 15;
    public int UploadWindowSeconds { get; set; } = 60;
    public int UploadSegmentsPerWindow { get; set; } = 3;

    public int AuthPermitLimit { get; set; } = 60;
    public int AuthWindowSeconds { get; set; } = 60;
    public int AuthSegmentsPerWindow { get; set; } = 4;

    /// <summary>
    /// Optional Redis connection string read from <c>ConnectionStrings:Redis</c> or
    /// <c>RateLimiting:RedisConnectionString</c>. Note: the built-in limiter currently
    /// runs in-process (single-replica mode) and emits a startup warning when set.
    /// </summary>
    public string? RedisConnectionString { get; set; }
}

public static class RateLimitingExtensions
{
    public static IServiceCollection AddAppRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .PostConfigure(opts =>
            {
                if (string.IsNullOrWhiteSpace(opts.RedisConnectionString))
                {
                    opts.RedisConnectionString = configuration.GetConnectionString("Redis");
                }
            });

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, ct) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "application/problem+json; charset=utf-8";

                int? retryAfterSeconds = null;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                    context.HttpContext.Response.Headers.RetryAfter =
                        retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
                }

                var problem = new
                {
                    type = "https://tools.ietf.org/html/rfc6585#section-4",
                    title = "Quá nhiều yêu cầu",
                    status = StatusCodes.Status429TooManyRequests,
                    detail = "Bạn đã vượt quá giới hạn tần suất yêu cầu. Vui lòng thử lại sau ít phút.",
                    code = "RATE_LIMIT_EXCEEDED",
                    message = "Bạn đã vượt quá giới hạn tần suất yêu cầu. Vui lòng thử lại sau.",
                    retryAfterSeconds
                };

                await context.HttpContext.Response.WriteAsJsonAsync(problem, ct).ConfigureAwait(false);
            };

            options.AddPolicy(RateLimitingPolicies.AiCopilotLimit, httpContext =>
            {
                var opts = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue;
                if (!opts.Enabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                return BuildSlidingWindowPartition(
                    $"copilot:{ResolvePartitionKey(httpContext)}",
                    opts.CopilotPermitLimit,
                    opts.CopilotWindowSeconds,
                    opts.CopilotSegmentsPerWindow);
            });

            options.AddPolicy(RateLimitingPolicies.DocumentUploadLimit, httpContext =>
            {
                var opts = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue;
                if (!opts.Enabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                return BuildSlidingWindowPartition(
                    $"upload:{ResolvePartitionKey(httpContext)}",
                    opts.UploadPermitLimit,
                    opts.UploadWindowSeconds,
                    opts.UploadSegmentsPerWindow);
            });

            options.AddPolicy(RateLimitingPolicies.AuthLimit, httpContext =>
            {
                var opts = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue;
                if (!opts.Enabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return BuildSlidingWindowPartition(
                    $"auth:ip:{remoteIp}",
                    opts.AuthPermitLimit,
                    opts.AuthWindowSeconds,
                    opts.AuthSegmentsPerWindow);
            });
        });

        return services;
    }

    public static IApplicationBuilder UseAppRateLimiting(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var opts = app.Services.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        if (!string.IsNullOrWhiteSpace(opts.RedisConnectionString))
        {
            app.Logger.LogWarning(
                "ConnectionStrings:Redis is configured, but rate limiting currently uses per-instance in-process SlidingWindowRateLimiter (single-replica mode). A distributed Redis-backed RateLimiter is required for multi-replica deployments.");
        }

        app.UseRateLimiter();
        return app;
    }

    private static RateLimitPartition<string> BuildSlidingWindowPartition(
        string partitionKey,
        int permitLimit,
        int windowSeconds,
        int segmentsPerWindow)
    {
        var effectiveLimit = Math.Max(1, permitLimit);
        var window = TimeSpan.FromSeconds(Math.Max(1, windowSeconds));
        var segments = Math.Max(1, segmentsPerWindow);

        return RateLimitPartition.GetSlidingWindowLimiter(
            partitionKey,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = effectiveLimit,
                Window = window,
                SegmentsPerWindow = segments,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    }

    public static string ResolvePartitionKey(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var tenantContext = httpContext.RequestServices.GetService<ITenantContext>();
        var tenantId = tenantContext?.TenantId;
        var userId = tenantContext?.UserId;

        if (!tenantId.HasValue && Guid.TryParse(httpContext.User.FindFirst("tid")?.Value, out var claimTid))
        {
            tenantId = claimTid;
        }

        if (!userId.HasValue && Guid.TryParse(httpContext.User.FindFirst("sub")?.Value, out var claimSub))
        {
            userId = claimSub;
        }

        if (tenantId.HasValue && userId.HasValue)
        {
            return $"{tenantId.Value:D}:{userId.Value:D}";
        }

        if (userId.HasValue)
        {
            return $"user:{userId.Value:D}";
        }

        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"ip:{remoteIp}";
    }
}
