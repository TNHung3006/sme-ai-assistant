using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Api.Authorization;
using SmeAssistant.Api.Endpoints;
using SmeAssistant.Api.Middleware;
using SmeAssistant.Api.Stubs;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDefaultModuleStubs();
builder.Services.AddIdentityTenancyModule(builder.Configuration, builder.Environment);
builder.Services.AddErpCoreModule();

static (bool UseInMemory, bool UseSqlite, string? ConnectionString) ResolveDatabaseMode(
    IConfiguration configuration,
    IHostEnvironment environment)
{
    var connectionString = configuration.GetConnectionString("DefaultConnection");
    var dbProvider = configuration["Database:Provider"];
    var useInMemory = string.Equals(dbProvider, "InMemory", StringComparison.OrdinalIgnoreCase)
        || (string.IsNullOrWhiteSpace(dbProvider)
            && string.IsNullOrWhiteSpace(connectionString)
            && environment.IsDevelopment());
    var useSqlite = string.Equals(dbProvider, "Sqlite", StringComparison.OrdinalIgnoreCase);
    return (useInMemory, useSqlite, connectionString);
}

static void ConfigureAppDbContext(IServiceProvider sp, DbContextOptionsBuilder opts)
{
    var config = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IHostEnvironment>();
    var (useInMemory, useSqlite, connectionString) = ResolveDatabaseMode(config, env);

    if (useInMemory)
    {
        var dbName = config["Database:InMemoryName"] ?? "SmeAssistantDev";
        opts.UseInMemoryDatabase(dbName);
    }
    else if (useSqlite)
    {
        var sqliteCs = string.IsNullOrWhiteSpace(connectionString) ? "DataSource=sme_assistant.db" : connectionString;
        opts.UseSqlite(sqliteCs);
        opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
    }
    else
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be configured for PostgreSQL.");
        }

        opts.UseNpgsql(connectionString);
        opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
    }
}

builder.Services.AddDbContext<IdentityDbContext>(ConfigureAppDbContext);
builder.Services.AddDbContext<ErpDbContext>(ConfigureAppDbContext);

builder.Services.AddHangfire((sp, config) =>
{
    var appConfig = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IHostEnvironment>();
    var (useInMemory, useSqlite, connectionString) = ResolveDatabaseMode(appConfig, env);

    config.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings();

    if (!useInMemory && !useSqlite && !string.IsNullOrWhiteSpace(connectionString))
    {
        config.UsePostgreSqlStorage(opts => opts.UseNpgsqlConnection(connectionString));
    }
    else
    {
        config.UseInMemoryStorage();
    }
});

if (builder.Configuration.GetValue("Hangfire:EnableServer", true))
{
    builder.Services.AddHangfireServer();
}

var app = builder.Build();

app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
app.UseAuthorization();

app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [new PlatformAdminHangfireAuthFilter()]
});

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "SmeAssistant.Api"
})).AllowAnonymous();

app.MapAuthEndpoints();
app.MapPlatformAdminEndpoints();
app.MapWorkspaceMemberEndpoints();
app.MapErpCatalogEndpoints();
app.MapErpTransactionEndpoints();

app.Run();

public partial class Program;
