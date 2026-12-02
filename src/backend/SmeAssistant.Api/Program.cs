using System.Data.Common;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.Logging;
using Hangfire.PostgreSql;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using SmeAssistant.Api.Authorization;
using SmeAssistant.Api.Endpoints;
using SmeAssistant.Api.Extensions;
using SmeAssistant.Api.Middleware;
using SmeAssistant.Api.Stubs;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AiAgent.Services;
using SmeAssistant.Modules.AnomalyAutomation.Hubs;
using SmeAssistant.Modules.AnomalyAutomation.Jobs;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.AddAppObservability();
builder.Services.AddDefaultModuleStubs();
builder.Services.AddIdentityTenancyModule(builder.Configuration, builder.Environment);
builder.Services.AddErpCoreModule();
builder.Services.AddDocumentRagModule(builder.Configuration);
builder.Services.AddAiAgentModule(builder.Configuration);
builder.Services.AddAnomalyAutomationModule(builder.Configuration);
builder.Services.AddAppRateLimiting(builder.Configuration);
builder.Services.AddSignalR();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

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

        opts.UseNpgsql(connectionString, npgsql => npgsql.UseVector());
        opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
    }
}

builder.Services.AddDbContext<IdentityDbContext>(ConfigureAppDbContext);
builder.Services.AddDbContext<ErpDbContext>(ConfigureAppDbContext);
builder.Services.AddDbContext<DocumentRagDbContext>(ConfigureAppDbContext);
builder.Services.AddDbContext<AiAgentDbContext>(ConfigureAppDbContext);
builder.Services.AddDbContext<AnomalyAutomationDbContext>(ConfigureAppDbContext);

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
        config.UseStorage(SharedInMemoryJobStorage.Instance);
    }
});

builder.Services.AddHostedService<ConditionalHangfireServerHostedService>();

var isBootstrapCli = args.Any(a => string.Equals(a, "--bootstrap-schema", StringComparison.OrdinalIgnoreCase));
var autoCreateSchema = builder.Configuration.GetValue("Database:AutoCreateSchema", false);

var app = builder.Build();

if (isBootstrapCli || autoCreateSchema)
{
    await SchemaBootstrapRunner.EnsureAllSchemasCreatedAsync(app.Services);
    if (isBootstrapCli)
    {
        return;
    }
}

app.UseForwardedHeaders();
app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
app.UseAuthorization();
app.UseAppRateLimiting();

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
app.MapApiSyncKeyEndpoints();
app.MapErpCatalogEndpoints();
app.MapErpTransactionEndpoints();
app.MapImportEndpoints();
app.MapExternalSyncEndpoints();
app.MapDocumentEndpoints();
app.MapCopilotChatEndpoints();
app.MapAiUsageEndpoints();
app.MapApprovalEndpoints();
app.MapAnomalyEndpoints();
app.MapHub<AlertsHub>("/hubs/alerts");

if (app.Configuration.GetValue("Hangfire:EnableServer", true))
{
    var recurringJobs = app.Services.GetRequiredService<IRecurringJobManager>();
    recurringJobs.AddOrUpdate<RunTenantAnomalyScansJob>(
        RunTenantAnomalyScansJob.RecurringJobId,
        job => job.ExecuteAllTenantsAsync(CancellationToken.None),
        Cron.Hourly);
}

app.Run();

public partial class Program;

public static class SchemaBootstrapRunner
{
    public static async Task EnsureAllSchemasCreatedAsync(
        IServiceProvider serviceProvider,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        using var scope = serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;

        var identityDb = sp.GetRequiredService<IdentityDbContext>();
        await identityDb.Database.EnsureCreatedAsync(ct).ConfigureAwait(false);

        await EnsureModuleTablesCreatedAsync(sp.GetRequiredService<ErpDbContext>(), ct).ConfigureAwait(false);
        await EnsureModuleTablesCreatedAsync(sp.GetRequiredService<DocumentRagDbContext>(), ct).ConfigureAwait(false);
        await EnsureModuleTablesCreatedAsync(sp.GetRequiredService<AiAgentDbContext>(), ct).ConfigureAwait(false);
        await EnsureModuleTablesCreatedAsync(sp.GetRequiredService<AnomalyAutomationDbContext>(), ct).ConfigureAwait(false);
    }

    private static async Task EnsureModuleTablesCreatedAsync(DbContext dbContext, CancellationToken ct)
    {
        if (!dbContext.Database.IsRelational())
        {
            await dbContext.Database.EnsureCreatedAsync(ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var creator = dbContext.GetService<IRelationalDatabaseCreator>();
            await creator.CreateTablesAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState is "42P07" or "42710")
        {
            // Schema tables or indexes already exist (idempotent bootstrap).
        }
        catch (DbException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            // SQLite table already exists (idempotent bootstrap).
        }
    }
}

internal sealed class ConditionalHangfireServerHostedService : IHostedService, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IConfiguration _configuration;
    private BackgroundJobServer? _server;

    public ConditionalHangfireServerHostedService(IServiceProvider serviceProvider, IConfiguration configuration)
    {
        _serviceProvider = serviceProvider;
        _configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_configuration.GetValue("Hangfire:EnableServer", true))
        {
            var storage = _serviceProvider.GetRequiredService<JobStorage>();
            var options = _serviceProvider.GetService<BackgroundJobServerOptions>() ?? new BackgroundJobServerOptions();
            options.Activator ??= _serviceProvider.GetService<JobActivator>();
            var processes = _serviceProvider.GetServices<IBackgroundProcess>();
            _server = new BackgroundJobServer(options, storage, processes);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_server is not null)
        {
            _server.SendStop();
            try
            {
                await _server.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host shutdown timeout elapsed while Hangfire background dispatchers were stopping.
            }
        }
    }

    public void Dispose() => _server?.Dispose();
}

internal sealed class SharedInMemoryJobStorage : JobStorage
{
    public static readonly SharedInMemoryJobStorage Instance = new();
    private readonly InMemoryStorage _inner = new();

    private SharedInMemoryJobStorage()
    {
    }

    public override IMonitoringApi GetMonitoringApi() => _inner.GetMonitoringApi();

    public override IStorageConnection GetConnection() => _inner.GetConnection();

    public override IEnumerable<IStateHandler> GetStateHandlers() => _inner.GetStateHandlers();

    public override void WriteOptionsToLog(ILog logger) => _inner.WriteOptionsToLog(logger);
}
