using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Extensions;

public static class RateLimitingPolicies
{
    public const string AiCopilotLimit = "AiCopilotLimit";
    public const string DocumentUploadLimit = "DocumentUploadLimit";
}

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

                var partitionKey = $"copilot:{ResolvePartitionKey(httpContext)}";
                var permitLimit = Math.Max(1, opts.CopilotPermitLimit);
                var window = TimeSpan.FromSeconds(Math.Max(1, opts.CopilotWindowSeconds));
                var segments = Math.Max(1, opts.CopilotSegmentsPerWindow);

                return RateLimitPartition.GetSlidingWindowLimiter(
                    partitionKey,
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = window,
                        SegmentsPerWindow = segments,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });

            options.AddPolicy(RateLimitingPolicies.DocumentUploadLimit, httpContext =>
            {
                var opts = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue;
                if (!opts.Enabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                var partitionKey = $"upload:{ResolvePartitionKey(httpContext)}";
                var permitLimit = Math.Max(1, opts.UploadPermitLimit);
                var window = TimeSpan.FromSeconds(Math.Max(1, opts.UploadWindowSeconds));
                var segments = Math.Max(1, opts.UploadSegmentsPerWindow);

                return RateLimitPartition.GetSlidingWindowLimiter(
                    partitionKey,
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = window,
                        SegmentsPerWindow = segments,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
        });

        return services;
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
