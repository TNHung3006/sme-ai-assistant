using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Api.Authorization;
using SmeAssistant.Api.Endpoints;
using SmeAssistant.Api.Middleware;
using SmeAssistant.Api.Stubs;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDefaultModuleStubs();
builder.Services.AddIdentityTenancyModule(builder.Configuration, builder.Environment);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
var dbProvider = builder.Configuration["Database:Provider"];
var useInMemory = string.Equals(dbProvider, "InMemory", StringComparison.OrdinalIgnoreCase)
    || (string.IsNullOrWhiteSpace(dbProvider)
        && string.IsNullOrWhiteSpace(connectionString)
        && builder.Environment.IsDevelopment());
var useSqlite = string.Equals(dbProvider, "Sqlite", StringComparison.OrdinalIgnoreCase);

if (useInMemory)
{
    var dbName = builder.Configuration["Database:InMemoryName"] ?? "SmeAssistantDev";
    builder.Services.AddDbContext<IdentityDbContext>(opts => opts.UseInMemoryDatabase(dbName));
}
else if (useSqlite)
{
    var sqliteCs = string.IsNullOrWhiteSpace(connectionString) ? "DataSource=sme_assistant.db" : connectionString;
    builder.Services.AddDbContext<IdentityDbContext>((sp, opts) =>
    {
        opts.UseSqlite(sqliteCs);
        opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
    });
}
else
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be configured for PostgreSQL.");
    }

    builder.Services.AddDbContext<IdentityDbContext>((sp, opts) =>
    {
        opts.UseNpgsql(connectionString);
        opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
    });
}

builder.Services.AddHangfire(config =>
{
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

app.Run();

public partial class Program;
