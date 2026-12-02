using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

public static class IdentityTenancyServiceCollectionExtensions
{
    private const string DevFallbackSigningKey = "DEV_ONLY_FALLBACK_SIGNING_KEY_REPLACE_IN_PROD_32_CHARS";

    /// <summary>
    /// Registers IdentityTenancy options, JWT Bearer authentication, authorization policies, and application services.
    /// The host application registers <see cref="Persistence.IdentityDbContext"/> with its configured EF Core provider.
    /// </summary>
    public static IServiceCollection AddIdentityTenancyModule(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services.TryAddSingleton(TimeProvider.System);

        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.PostConfigure<JwtOptions>(opts =>
        {
            if (string.IsNullOrWhiteSpace(opts.SigningKey))
            {
                if (!environment.IsDevelopment())
                {
                    throw new InvalidOperationException("Jwt:SigningKey must be configured outside Development.");
                }

                opts.SigningKey = DevFallbackSigningKey;
            }
        });

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationDefaults.AuthenticationScheme,
                _ => { });
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();

        services.AddIdentityTenancyPolicies();

        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IPlatformAdminService, PlatformAdminService>();
        services.AddScoped<IWorkspaceMemberService, WorkspaceMemberService>();
        services.AddScoped<IApiSyncKeyService, ApiSyncKeyService>();

        return services;
    }

    private sealed class ConfigureJwtBearerOptions : IConfigureNamedOptions<JwtBearerOptions>
    {
        private readonly IOptions<JwtOptions> _jwtOptions;
        private readonly TimeProvider _timeProvider;

        public ConfigureJwtBearerOptions(IOptions<JwtOptions> jwtOptions, TimeProvider timeProvider)
        {
            _jwtOptions = jwtOptions;
            _timeProvider = timeProvider;
        }

        public void Configure(string? name, JwtBearerOptions options)
        {
            if (name != JwtBearerDefaults.AuthenticationScheme)
            {
                return;
            }

            var jwt = _jwtOptions.Value;
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwt.Issuer,
                ValidateAudience = true,
                ValidAudience = jwt.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = TokenCryptoHelper.BuildSigningKey(jwt.SigningKey),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
                NameClaimType = "sub",
                RoleClaimType = "role",
                LifetimeValidator = (notBefore, expires, _, _) =>
                {
                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    if (notBefore.HasValue && now < notBefore.Value)
                    {
                        return false;
                    }

                    return expires.HasValue && now < expires.Value;
                }
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrWhiteSpace(accessToken) &&
                        path.StartsWithSegments("/hubs/alerts", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Token = accessToken;
                    }

                    return Task.CompletedTask;
                }
            };
        }

        public void Configure(JwtBearerOptions options) => Configure(JwtBearerDefaults.AuthenticationScheme, options);
    }
}
