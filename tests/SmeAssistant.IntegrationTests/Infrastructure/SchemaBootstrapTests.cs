using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.Infrastructure;

public sealed class SchemaBootstrapTests
{
    [Fact]
    public async Task SchemaBootstrapRunner_CreatesAllFiveDbContextTablesIdempotentlyOnFreshSqlite()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"sme_schema_bootstrap_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=5";

        try
        {
            var services = new ServiceCollection();
            services.AddScoped<MutableTenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
            services.AddScoped<TenantSessionInterceptor>();

            void ConfigureSqlite(IServiceProvider sp, DbContextOptionsBuilder opts)
            {
                opts.UseSqlite(connectionString);
                opts.AddInterceptors(sp.GetRequiredService<TenantSessionInterceptor>());
            }

            services.AddDbContext<IdentityDbContext>(ConfigureSqlite);
            services.AddDbContext<ErpDbContext>(ConfigureSqlite);
            services.AddDbContext<DocumentRagDbContext>(ConfigureSqlite);
            services.AddDbContext<AiAgentDbContext>(ConfigureSqlite);
            services.AddDbContext<AnomalyAutomationDbContext>(ConfigureSqlite);

            await using var provider = services.BuildServiceProvider();

            // First invocation on fresh database creates all 5 module schemas cleanly
            await SchemaBootstrapRunner.EnsureAllSchemasCreatedAsync(provider);

            // Second invocation must be idempotent (no table-already-exists crash)
            await SchemaBootstrapRunner.EnsureAllSchemasCreatedAsync(provider);

            var createdTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                createdTables.Add(reader.GetString(0));
            }

            // Representative tables across all 5 DbContexts
            var expectedTables = new[]
            {
                "users",
                "tenants",
                "tenant_memberships",
                "products",
                "sales_orders",
                "invoices",
                "documents",
                "document_chunks",
                "chat_sessions",
                "ai_query_logs",
                "anomalies",
                "action_proposals"
            };

            foreach (var table in expectedTables)
            {
                Assert.Contains(table, createdTables);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var path = dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
