using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.Infrastructure;

internal static class PostgresTestSchemaHelper
{
    public static async Task EnsureAllSecondaryModuleTablesAsync(
        string connectionString,
        MutableTenantContext tenantContext,
        TenantSessionInterceptor interceptor,
        bool includeErp = true,
        bool includeDocumentRag = true,
        bool includeAiAgent = true,
        bool includeAnomaly = true)
    {
        if (includeErp)
        {
            await using var erpDb = new ErpDbContext(
                new DbContextOptionsBuilder<ErpDbContext>().UseNpgsql(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        if (includeDocumentRag)
        {
            await using var docDb = new DocumentRagDbContext(
                new DbContextOptionsBuilder<DocumentRagDbContext>()
                    .UseNpgsql(connectionString, npgsql => npgsql.UseVector())
                    .AddInterceptors(interceptor)
                    .Options,
                tenantContext);
            await docDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        if (includeAiAgent)
        {
            await using var aiDb = new AiAgentDbContext(
                new DbContextOptionsBuilder<AiAgentDbContext>().UseNpgsql(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        if (includeAnomaly)
        {
            await using var anomalyDb = new AnomalyAutomationDbContext(
                new DbContextOptionsBuilder<AnomalyAutomationDbContext>().UseNpgsql(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }
    }
}
