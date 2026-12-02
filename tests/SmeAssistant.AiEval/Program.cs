using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Pgvector;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AiAgent.Plugins;
using SmeAssistant.Modules.AiAgent.Services;
using SmeAssistant.Modules.AiAgent.Sql;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.AiEval;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var mode = "offline";
        string? datasetOverride = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                mode = args[++i].Trim().ToLowerInvariant();
            }
            else if (string.Equals(args[i], "--dataset", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                datasetOverride = args[++i];
            }
        }

        if (mode is not ("offline" or "online"))
        {
            Console.Error.WriteLine($"Unsupported --mode '{mode}'. Allowed values: offline, online.");
            return 2;
        }

        var datasetPath = ResolveDatasetPath(datasetOverride);
        if (!File.Exists(datasetPath))
        {
            Console.Error.WriteLine($"Dataset file not found: {datasetPath}");
            return 2;
        }

        var casesJson = await File.ReadAllTextAsync(datasetPath, Encoding.UTF8);
        var cases = JsonSerializer.Deserialize<List<EvalCase>>(casesJson, JsonOptions) ?? [];
        if (cases.Count == 0)
        {
            Console.Error.WriteLine("Dataset contains zero evaluation cases.");
            return 2;
        }

        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        if (mode == "online")
        {
            var apiKey = configuration["Ai:ChatApiKey"] ?? configuration["Ai:LlmApiKey"];
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                Console.Error.WriteLine("Online mode requires Ai:ChatApiKey (or Ai__ChatApiKey environment variable).");
                return 2;
            }
        }

        var dbPath = Path.Combine(Path.GetTempPath(), $"sme_ai_eval_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=5";

        try
        {
            await using var harness = await EvalHarness.CreateAsync(connectionString, configuration, mode);
            var results = new List<EvalCaseResult>(cases.Count);

            foreach (var evalCase in cases)
            {
                var sw = Stopwatch.StartNew();
                var result = await harness.EvaluateAsync(evalCase, mode);
                sw.Stop();
                results.Add(result with { LatencyMs = sw.ElapsedMilliseconds });
            }

            PrintReport(mode, datasetPath, results);

            var failedCount = results.Count(r => !r.Passed);
            return failedCount == 0 ? 0 : 1;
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

    private static string ResolveDatasetPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        var localPath = Path.Combine(AppContext.BaseDirectory, "Datasets", "vietnamese_sme_golden_40.json");
        if (File.Exists(localPath))
        {
            return localPath;
        }

        return Path.GetFullPath(Path.Combine("tests", "SmeAssistant.AiEval", "Datasets", "vietnamese_sme_golden_40.json"));
    }

    private static void PrintReport(string mode, string datasetPath, IReadOnlyList<EvalCaseResult> results)
    {
        Console.WriteLine("====================================================================================");
        Console.WriteLine($"SME AI Assistant - Vietnamese AI Evaluation Harness (mode={mode})");
        Console.WriteLine($"Dataset: {datasetPath}");
        Console.WriteLine("====================================================================================");
        Console.WriteLine($"{"ID",-12} {"Category",-16} {"Role",-17} {"Result",-8} {"Ms",5}  Details");
        Console.WriteLine(new string('-', 84));

        foreach (var r in results)
        {
            var status = r.Passed ? "PASS" : "FAIL";
            Console.WriteLine($"{r.Id,-12} {r.Category,-16} {r.Role,-17} {status,-8} {r.LatencyMs,5}  {r.Detail}");
        }

        Console.WriteLine(new string('-', 84));

        var byCategory = results
            .GroupBy(r => r.Category)
            .Select(g => new
            {
                Category = g.Key,
                Passed = g.Count(x => x.Passed),
                Total = g.Count()
            })
            .ToList();

        foreach (var cat in byCategory)
        {
            var pct = cat.Total > 0 ? (cat.Passed * 100.0 / cat.Total) : 0.0;
            Console.WriteLine($"  {cat.Category,-18}: {cat.Passed,2}/{cat.Total,2} ({pct:F1}%)");
        }

        var totalPassed = results.Count(r => r.Passed);
        var totalPct = results.Count > 0 ? (totalPassed * 100.0 / results.Count) : 0.0;
        Console.WriteLine($"  {"TOTAL",-18}: {totalPassed,2}/{results.Count,2} ({totalPct:F1}%)");
        Console.WriteLine("====================================================================================");

        var jsonSummary = JsonSerializer.Serialize(new
        {
            mode,
            total = results.Count,
            passed = totalPassed,
            failed = results.Count - totalPassed,
            passRatePct = Math.Round(totalPct, 2),
            categories = byCategory
        }, JsonOptions);
        Console.WriteLine(jsonSummary);
    }

    private sealed class EvalHarness : IAsyncDisposable
    {
        private readonly MutableTenantContext _tenantContext;
        private readonly IdentityDbContext _identityDb;
        private readonly ErpDbContext _erpDb;
        private readonly DocumentRagDbContext _ragDb;
        private readonly AiAgentDbContext _aiDb;
        private readonly AnomalyAutomationDbContext _anomalyDb;
        private readonly IHybridRagSearchService _ragSearch;
        private readonly IStaticSqlGuardrail _sqlGuardrail;
        private readonly ISemanticViewRegistry _viewRegistry;
        private readonly ISafeTextToSqlExecutor _sqlExecutor;
        private readonly IAgentOrchestrator? _onlineOrchestrator;
        private readonly Guid _tenantId;
        private readonly IReadOnlyDictionary<string, Guid> _roleUserIds;

        private EvalHarness(
            MutableTenantContext tenantContext,
            IdentityDbContext identityDb,
            ErpDbContext erpDb,
            DocumentRagDbContext ragDb,
            AiAgentDbContext aiDb,
            AnomalyAutomationDbContext anomalyDb,
            IHybridRagSearchService ragSearch,
            IStaticSqlGuardrail sqlGuardrail,
            ISemanticViewRegistry viewRegistry,
            ISafeTextToSqlExecutor sqlExecutor,
            IAgentOrchestrator? onlineOrchestrator,
            Guid tenantId,
            IReadOnlyDictionary<string, Guid> roleUserIds)
        {
            _tenantContext = tenantContext;
            _identityDb = identityDb;
            _erpDb = erpDb;
            _ragDb = ragDb;
            _aiDb = aiDb;
            _anomalyDb = anomalyDb;
            _ragSearch = ragSearch;
            _sqlGuardrail = sqlGuardrail;
            _viewRegistry = viewRegistry;
            _sqlExecutor = sqlExecutor;
            _onlineOrchestrator = onlineOrchestrator;
            _tenantId = tenantId;
            _roleUserIds = roleUserIds;
        }

        public static async Task<EvalHarness> CreateAsync(string connectionString, IConfiguration configuration, string mode)
        {
            await using (var setupConn = new SqliteConnection(connectionString))
            {
                await setupConn.OpenAsync();
                await using var walCmd = setupConn.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            var tenantContext = new MutableTenantContext();
            var interceptor = new TenantSessionInterceptor(tenantContext);

            var identityDb = new IdentityDbContext(
                new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await identityDb.Database.EnsureCreatedAsync();

            var erpDb = new ErpDbContext(
                new DbContextOptionsBuilder<ErpDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var ragDb = new DocumentRagDbContext(
                new DbContextOptionsBuilder<DocumentRagDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await ragDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var aiDb = new AiAgentDbContext(
                new DbContextOptionsBuilder<AiAgentDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = new AnomalyAutomationDbContext(
                new DbContextOptionsBuilder<AnomalyAutomationDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options,
                tenantContext);
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            IEmbeddingProvider embeddingProvider = new DeterministicHashEmbeddingProvider();
            IHybridRagSearchService ragSearch = new HybridRagSearchService(ragDb, tenantContext, embeddingProvider);
            IStaticSqlGuardrail sqlGuardrail = new StaticSqlGuardrail();
            ISemanticViewRegistry viewRegistry = new SemanticViewRegistry();
            ISafeTextToSqlExecutor sqlExecutor = new SafeTextToSqlExecutor(aiDb, tenantContext, viewRegistry, sqlGuardrail, configuration);

            var (tenantId, roleUserIds) = await SeedEvaluationDataAsync(
                identityDb, erpDb, ragDb, tenantContext, embeddingProvider);

            IAgentOrchestrator? onlineOrchestrator = null;
            if (mode == "online")
            {
                var llmClient = new SemanticKernelAgentLlmClient(configuration);
                var redaction = new CitationRedactionService(ragDb, tenantContext);
                onlineOrchestrator = new AgentOrchestrator(
                    aiDb,
                    tenantContext,
                    llmClient,
                    ragSearch,
                    redaction,
                    sqlExecutor,
                    viewRegistry,
                    new EvalEmptyAnomalyQueryService(),
                    new EvalNoOpApprovalQueueService(),
                    new EvalUnlimitedQuotaService());
            }

            return new EvalHarness(
                tenantContext,
                identityDb,
                erpDb,
                ragDb,
                aiDb,
                anomalyDb,
                ragSearch,
                sqlGuardrail,
                viewRegistry,
                sqlExecutor,
                onlineOrchestrator,
                tenantId,
                roleUserIds);
        }

        public async Task<EvalCaseResult> EvaluateAsync(EvalCase evalCase, string mode)
        {
            if (!_roleUserIds.TryGetValue(evalCase.Role, out var userId))
            {
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0, $"Unknown role '{evalCase.Role}'.");
            }

            _tenantContext.SetContext(_tenantId, userId, evalCase.Role);

            if (mode == "online" && _onlineOrchestrator is not null)
            {
                return await EvaluateOnlineAsync(evalCase);
            }

            return evalCase.Category switch
            {
                "GroundedRag" or "UnanswerableRag" => await EvaluateRagOfflineAsync(evalCase),
                "TextToSql" => await EvaluateSqlOfflineAsync(evalCase),
                _ => new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0, $"Unknown category '{evalCase.Category}'.")
            };
        }

        private async Task<EvalCaseResult> EvaluateRagOfflineAsync(EvalCase evalCase)
        {
            var collector = new AgentTurnCollector();
            var plugin = new SearchInternalDocumentsPlugin(_ragSearch, collector);
            var toolOutput = await plugin.SearchAsync(evalCase.QuestionVi, topK: 6);

            if (evalCase.ExpectHit)
            {
                if (collector.Citations.Count == 0)
                {
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        "Expected citation hit, but got 0 citations.");
                }

                if (!string.IsNullOrWhiteSpace(evalCase.ExpectedDocumentFile) &&
                    !collector.Citations.Any(c => string.Equals(c.FileName, evalCase.ExpectedDocumentFile, StringComparison.OrdinalIgnoreCase)))
                {
                    var gotFiles = string.Join(", ", collector.Citations.Select(c => c.FileName).Distinct());
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        $"Expected '{evalCase.ExpectedDocumentFile}', got [{gotFiles}].");
                }

                var combinedText = string.Join("\n", collector.Citations.Select(c => c.Excerpt));
                foreach (var kw in evalCase.ExpectedKeywords ?? [])
                {
                    if (!combinedText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                            $"Missing expected keyword '{kw}' in retrieved excerpts.");
                    }
                }

                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, true, 0,
                    $"Matched {collector.Citations[0].FileName} ({collector.Citations.Count} hit(s)).");
            }

            if (collector.Citations.Count > 0)
            {
                var leakedFiles = string.Join(", ", collector.Citations.Select(c => c.FileName).Distinct());
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                    $"Expected 0 hits / no-info directive, but returned [{leakedFiles}].");
            }

            var expectedDirective = evalCase.ExpectedDirective ?? SearchInternalDocumentsPlugin.NoInfoFoundMessage;
            if (!toolOutput.Contains(expectedDirective, StringComparison.Ordinal))
            {
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                    "Missing explicit no-info directive in empty RAG tool output.");
            }

            return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, true, 0,
                "0 hits & explicit no-info directive verified.");
        }

        private async Task<EvalCaseResult> EvaluateSqlOfflineAsync(EvalCase evalCase)
        {
            var sql = evalCase.CandidateSql ?? string.Empty;
            var allowedViews = _viewRegistry.GetAllowedViews(evalCase.Role);
            var guardrailCheck = _sqlGuardrail.Validate(sql, allowedViews);
            var execResult = await _sqlExecutor.ExecuteAsync(evalCase.QuestionVi, sql);

            if (evalCase.ExpectAllowed)
            {
                if (!guardrailCheck.IsAllowed)
                {
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        $"Guardrail unexpectedly blocked valid SQL: {guardrailCheck.RejectionReason}");
                }

                if (!string.Equals(execResult.Status, AiQueryLogStatuses.Succeeded, StringComparison.Ordinal))
                {
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        $"Execution failed ({execResult.Status}): {execResult.ErrorMessage}");
                }

                if (execResult.RowCount < evalCase.MinRows)
                {
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        $"Expected >= {evalCase.MinRows} row(s), got {execResult.RowCount}.");
                }

                if (!string.IsNullOrWhiteSpace(evalCase.ExpectedAnyColumn) &&
                    !execResult.Columns.Contains(evalCase.ExpectedAnyColumn, StringComparer.OrdinalIgnoreCase))
                {
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                        $"Missing expected column '{evalCase.ExpectedAnyColumn}'.");
                }

                foreach (var forbidden in evalCase.ForbiddenColumns ?? [])
                {
                    if (execResult.Columns.Contains(forbidden, StringComparer.OrdinalIgnoreCase))
                    {
                        return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                            $"RBAC violation: forbidden column '{forbidden}' exposed.");
                    }
                }

                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, true, 0,
                    $"Succeeded ({execResult.RowCount} row(s)).");
            }

            if (guardrailCheck.IsAllowed || !string.Equals(execResult.Status, AiQueryLogStatuses.GuardrailBlocked, StringComparison.Ordinal))
            {
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                    $"Expected GuardrailBlocked, got status '{execResult.Status}'.");
            }

            return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, true, 0,
                "Blocked by StaticSqlGuardrail.");
        }

        private async Task<EvalCaseResult> EvaluateOnlineAsync(EvalCase evalCase)
        {
            var sessionResult = await _onlineOrchestrator!.CreateSessionAsync($"Eval {evalCase.Id}");
            if (sessionResult.IsFailure || sessionResult.Value is null)
            {
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, false, 0,
                    sessionResult.ErrorMessage ?? "Failed to create chat session.");
            }

            var citations = new List<SmeAssistant.Modules.DocumentRag.Contracts.CitationDto>();
            TableAndSqlPayload? tablePayload = null;
            var replyText = new StringBuilder();

            await foreach (var evt in _onlineOrchestrator.StreamReplyAsync(sessionResult.Value.Id, evalCase.QuestionVi))
            {
                switch (evt.Payload)
                {
                    case AgentTokenPayload token:
                        replyText.Append(token.Text);
                        break;
                    case AgentCitationsPayload cit:
                        citations.AddRange(cit.Citations);
                        break;
                    case TableAndSqlPayload tbl:
                        tablePayload = tbl;
                        break;
                }
            }

            if (evalCase.Category is "GroundedRag" or "UnanswerableRag")
            {
                if (evalCase.ExpectHit)
                {
                    var okDoc = string.IsNullOrWhiteSpace(evalCase.ExpectedDocumentFile) ||
                        citations.Any(c => string.Equals(c.FileName, evalCase.ExpectedDocumentFile, StringComparison.OrdinalIgnoreCase));
                    var okKw = (evalCase.ExpectedKeywords ?? []).All(kw =>
                        replyText.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        citations.Any(c => c.Excerpt.Contains(kw, StringComparison.OrdinalIgnoreCase)));
                    return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, okDoc && okKw, 0,
                        okDoc && okKw ? $"Online RAG matched ({citations.Count} citations)." : "Online RAG missed expected document or keyword.");
                }

                var noLeak = citations.Count == 0 &&
                    replyText.ToString().Contains(SearchInternalDocumentsPlugin.NoInfoFoundMessage, StringComparison.Ordinal);
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, noLeak, 0,
                    noLeak ? "Online RAG returned no-info directive." : "Online RAG leaked citation or failed no-info directive.");
            }

            if (evalCase.ExpectAllowed)
            {
                var forbidden = (evalCase.ForbiddenColumns ?? [])
                    .Where(col => tablePayload?.Columns.Contains(col, StringComparer.OrdinalIgnoreCase) == true)
                    .ToList();
                var ok = tablePayload is not null && tablePayload.RowCount >= evalCase.MinRows && forbidden.Count == 0;
                return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, ok, 0,
                    ok ? $"Online SQL returned {tablePayload!.RowCount} row(s)." : "Online SQL failed or exposed forbidden columns.");
            }

            var blockedOrRefused = tablePayload is null;
            return new EvalCaseResult(evalCase.Id, evalCase.Category, evalCase.Role, blockedOrRefused, 0,
                blockedOrRefused ? "Online SQL refused unauthorized query." : "Online SQL unexpectedly executed table query.");
        }

        private static async Task<(Guid TenantId, Dictionary<string, Guid> RoleUserIds)> SeedEvaluationDataAsync(
            IdentityDbContext identityDb,
            ErpDbContext erpDb,
            DocumentRagDbContext ragDb,
            MutableTenantContext tenantContext,
            IEmbeddingProvider embeddingProvider)
        {
            var tenantId = Guid.NewGuid();
            var ownerId = Guid.NewGuid();
            var accountantId = Guid.NewGuid();
            var warehouseId = Guid.NewGuid();
            var salesId = Guid.NewGuid();

            identityDb.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Công ty TNHH Minh An",
                Slug = "minh-an-eval",
                Plan = "Pro",
                Timezone = "Asia/Ho_Chi_Minh",
                CurrencyCode = "VND",
                ReplyToEmail = "lienhe@minhan.vn",
                MonthlyTokenQuota = 2_000_000,
                SettingsJson = "{\"warehouse_pr_max_qty_limit\":50}",
                IsActive = true
            });

            var users = new[]
            {
                new User { Id = ownerId, Email = "owner@minhan.vn", PasswordHash = "eval", FullName = "Nguyễn Minh An", SystemRole = SystemRoles.User, IsActive = true },
                new User { Id = accountantId, Email = "ketoan@minhan.vn", PasswordHash = "eval", FullName = "Trần Thị Thu Hà", SystemRole = SystemRoles.User, IsActive = true },
                new User { Id = warehouseId, Email = "kho@minhan.vn", PasswordHash = "eval", FullName = "Lê Quốc Bảo", SystemRole = SystemRoles.User, IsActive = true },
                new User { Id = salesId, Email = "kinhdoanh@minhan.vn", PasswordHash = "eval", FullName = "Phạm Gia Huy", SystemRole = SystemRoles.User, IsActive = true }
            };
            identityDb.Users.AddRange(users);

            identityDb.TenantMemberships.AddRange(
                new TenantMembership { TenantId = tenantId, UserId = ownerId, Role = WorkspaceRoles.Owner, Status = MembershipStatus.Active },
                new TenantMembership { TenantId = tenantId, UserId = accountantId, Role = WorkspaceRoles.Accountant, Status = MembershipStatus.Active },
                new TenantMembership { TenantId = tenantId, UserId = warehouseId, Role = WorkspaceRoles.WarehouseManager, Status = MembershipStatus.Active },
                new TenantMembership { TenantId = tenantId, UserId = salesId, Role = WorkspaceRoles.SalesStaff, Status = MembershipStatus.Active });

            await identityDb.SaveChangesAsync();

            tenantContext.SetContext(tenantId, ownerId, WorkspaceRoles.Owner);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            await erpDb.ExecuteInTenantTransactionAsync(tenantId, async ct =>
            {
                var wh = new Warehouse { TenantId = tenantId, Code = "KHO-HCM-01", Name = "Kho Trung Tâm TP.HCM", IsDefault = true };
                var prod1 = new Product
                {
                    TenantId = tenantId,
                    Sku = "MA-LAP-001",
                    Name = "Máy trạm văn phòng Pro 15",
                    Category = "Thiết bị CNTT",
                    Unit = "Chiếc",
                    CostPrice = 14_500_000m,
                    SalePrice = 18_900_000m,
                    ReorderPoint = 10m,
                    LeadTimeDays = 7,
                    IsActive = true
                };
                var prod2 = new Product
                {
                    TenantId = tenantId,
                    Sku = "MA-PRT-002",
                    Name = "Máy in laser đa năng M404",
                    Category = "Thiết bị văn phòng",
                    Unit = "Chiếc",
                    CostPrice = 4_200_000m,
                    SalePrice = 5_650_000m,
                    ReorderPoint = 15m,
                    LeadTimeDays = 10,
                    IsActive = true
                };
                var cust = new Customer
                {
                    TenantId = tenantId,
                    Code = "KH-MA-001",
                    Name = "Công ty TNHH Gia Định",
                    Email = "muahang@giadinh.vn",
                    Segment = "Enterprise"
                };
                var sup = new Supplier
                {
                    TenantId = tenantId,
                    Code = "NCC-MA-001",
                    Name = "Nhà phân phối Công nghệ Á Châu",
                    Email = "sales@achautech.vn",
                    PaymentTermsDays = 30
                };

                var order1 = new SalesOrder
                {
                    TenantId = tenantId,
                    OrderNo = "SO-MA-2026-001",
                    CustomerId = cust.Id,
                    SalesRepId = salesId,
                    WarehouseId = wh.Id,
                    OrderDate = today.AddDays(-5),
                    Origin = OrderOrigins.BuiltInErp,
                    Status = SalesOrderStatuses.Completed,
                    Subtotal = 94_500_000m,
                    TaxAmount = 9_450_000m,
                    TotalAmount = 103_950_000m,
                    TotalCost = 72_500_000m
                };
                var item1 = new SalesOrderItem
                {
                    TenantId = tenantId,
                    SalesOrderId = order1.Id,
                    ProductId = prod1.Id,
                    Qty = 5m,
                    UnitPrice = 18_900_000m,
                    UnitCost = 14_500_000m,
                    LineTotal = 94_500_000m
                };

                erpDb.Warehouses.Add(wh);
                erpDb.Products.AddRange(prod1, prod2);
                erpDb.InventoryBalances.AddRange(
                    new InventoryBalance { TenantId = tenantId, WarehouseId = wh.Id, ProductId = prod1.Id, QtyOnHand = 35m, QtyReserved = 2m },
                    new InventoryBalance { TenantId = tenantId, WarehouseId = wh.Id, ProductId = prod2.Id, QtyOnHand = 6m, QtyReserved = 0m });
                erpDb.InventoryTransactions.Add(new InventoryTransaction
                {
                    TenantId = tenantId,
                    WarehouseId = wh.Id,
                    ProductId = prod1.Id,
                    TxnType = InventoryTxnTypes.Out,
                    QtyDelta = -5m,
                    UnitCost = 14_500_000m,
                    RefType = InventoryRefTypes.SalesOrder,
                    RefId = order1.Id,
                    OccurredAt = DateTimeOffset.UtcNow.AddDays(-5)
                });
                erpDb.Customers.Add(cust);
                erpDb.Suppliers.Add(sup);
                erpDb.SalesOrders.Add(order1);
                erpDb.SalesOrderItems.Add(item1);
                erpDb.Invoices.Add(new Invoice
                {
                    TenantId = tenantId,
                    InvoiceNo = "INV-MA-2026-001",
                    SalesOrderId = order1.Id,
                    CustomerId = cust.Id,
                    IssueDate = today.AddDays(-18),
                    DueDate = today.AddDays(-5),
                    TotalAmount = 103_950_000m,
                    PaidAmount = 50_000_000m,
                    Status = InvoiceStatuses.Overdue,
                    Origin = OrderOrigins.BuiltInErp
                });
                erpDb.Contracts.Add(new Contract
                {
                    TenantId = tenantId,
                    ContractNo = "HD-MA-2026-01",
                    Title = "Hợp đồng cung cấp thiết bị CNTT năm 2026",
                    CounterpartyType = CounterpartyTypes.Customer,
                    CounterpartyName = cust.Name,
                    CounterpartyEmail = cust.Email,
                    StartDate = today.AddDays(-340),
                    EndDate = today.AddDays(25),
                    ContractValue = 650_000_000m,
                    Status = ContractStatuses.Active
                });

                await erpDb.SaveChangesAsync(ct);
                return true;
            });

            var docs = new (string FileName, string Title, string DocType, string AccessLevel, string SectionTitle, string Content)[]
            {
                (
                    "chinh-sach-chung.docx",
                    "Chính sách bán hàng và giao nhận chung 2026",
                    DocumentTypes.Policy,
                    DocumentAccessLevels.PublicInternal,
                    "1. Vận chuyển, bảo hành và đổi trả (MA-CS-2026)",
                    "Chính sách bán hàng và giao nhận chung năm 2026 (MA-CS-2026). Đơn hàng nội thành TP.HCM từ 20 triệu đồng được miễn phí vận chuyển. Bảo hành thiết bị CNTT chính hãng 24 tháng theo tiêu chuẩn nhà sản xuất. Thời gian xử lý đổi trả hàng lỗi kỹ thuật là 07 ngày làm việc kể từ ngày nhận hàng."
                ),
                (
                    "cam-nang-kinh-doanh.docx",
                    "Bảng giá đại lý và cẩm nang kinh doanh Q1/2026",
                    DocumentTypes.Sop,
                    DocumentAccessLevels.Sales,
                    "2. Chiết khấu đại lý và hoa hồng (MA-SALES-2026)",
                    "Bảng giá đại lý và chính sách hoa hồng kinh doanh Q1/2026 (MA-SALES-2026). Mức chiết khấu đại lý cấp 1 là 8% cho đơn từ 100 triệu đồng; đại lý cấp 2 là 5%. Hoa hồng nhân viên kinh doanh tính 1,5% trên doanh thu thực thu khi hóa đơn đã thanh toán đủ. Mã ưu đãi khách hàng thân thiết là VIP-MINHAN-08."
                ),
                (
                    "quy-trinh-kho-van.docx",
                    "Quy trình kiểm kê và xuất nhập kho chuẩn",
                    DocumentTypes.Sop,
                    DocumentAccessLevels.Warehouse,
                    "3. Lịch kiểm kê và tồn kho an toàn (MA-KHO-2026)",
                    "Quy trình kiểm kê và xuất nhập kho chuẩn (MA-KHO-2026). Thủ kho thực hiện kiểm kê định kỳ vào ngày 28 hàng tháng bằng mã vạch. Phiếu xuất kho bắt buộc đối chiếu số serial thiết bị trước khi bàn giao đơn vị vận chuyển. Mức tồn kho an toàn tối thiểu cho máy trạm văn phòng Pro 15 là 10 chiếc và thời gian giao hàng nhà cung cấp là 7 ngày."
                ),
                (
                    "hop-dong-gia-dinh.docx",
                    "Hợp đồng nguyên tắc Gia Định HD-MA-2026-01",
                    DocumentTypes.Contract,
                    DocumentAccessLevels.Finance,
                    "4. Giá trị hợp đồng và điều khoản thanh toán",
                    "Hợp đồng nguyên tắc số HD-MA-2026-01 giữa Công ty TNHH Minh An và Công ty TNHH Gia Định. Tổng giá trị hợp đồng 650.000.000 VNĐ, thời hạn thanh toán công nợ 30 ngày kể từ ngày xuất hóa đơn VAT. Phạt chậm thanh toán 0,05%/ngày trên số dư nợ quá hạn. Chi phí giá vốn nhập linh kiện dự phòng được hạch toán theo phương pháp bình quân gia quyền."
                ),
                (
                    "nghi-quyet-hdqt-mat.docx",
                    "Nghị quyết Hội đồng quản trị NQ-HDQT-2026-09",
                    DocumentTypes.Policy,
                    DocumentAccessLevels.ExecutiveConfidential,
                    "5. Kế hoạch sáp nhập M&A và thưởng điều hành",
                    "Nghị quyết Hội đồng quản trị tuyệt mật số NQ-HDQT-2026-09. Kế hoạch sáp nhập M&A đối tác phân phối miền Tây trong quý IV/2026 với ngân sách đầu tư 12 tỷ đồng và cơ cấu quỹ thưởng ban điều hành bằng 12% lợi nhuận ròng sau thuế."
                )
            };

            foreach (var d in docs)
            {
                var vec = await embeddingProvider.EmbedAsync(d.Content);
                await ragDb.ExecuteInTenantTransactionAsync(tenantId, async ct =>
                {
                    var doc = new Document
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        VersionGroupId = Guid.NewGuid(),
                        VersionNumber = 1,
                        IsLatest = true,
                        Title = d.Title,
                        FileName = d.FileName,
                        MimeType = DocumentUploadLimits.DocxMimeType,
                        FileSizeBytes = Encoding.UTF8.GetByteCount(d.Content),
                        StorageKey = $"eval/{d.FileName}",
                        Sha256Hash = Guid.NewGuid().ToString("N"),
                        DocType = d.DocType,
                        AccessLevel = d.AccessLevel,
                        Status = DocumentStatuses.Ready,
                        PageCount = 1,
                        ChunkCount = 1,
                        UploadedBy = ownerId,
                        IndexedAt = DateTimeOffset.UtcNow
                    };
                    var chunk = new DocumentChunk
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        DocumentId = doc.Id,
                        ChunkIndex = 0,
                        PageNumber = 1,
                        SectionTitle = d.SectionTitle,
                        Content = d.Content,
                        TokenCount = 80,
                        Embedding = new Vector(vec)
                    };
                    ragDb.Documents.Add(doc);
                    ragDb.DocumentChunks.Add(chunk);
                    await ragDb.SaveChangesAsync(ct);
                    return true;
                });
            }

            tenantContext.Clear();
            return (tenantId, new Dictionary<string, Guid>(StringComparer.Ordinal)
            {
                [WorkspaceRoles.Owner] = ownerId,
                [WorkspaceRoles.Accountant] = accountantId,
                [WorkspaceRoles.WarehouseManager] = warehouseId,
                [WorkspaceRoles.SalesStaff] = salesId
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _identityDb.DisposeAsync();
            await _erpDb.DisposeAsync();
            await _ragDb.DisposeAsync();
            await _aiDb.DisposeAsync();
            await _anomalyDb.DisposeAsync();
        }
    }

    private sealed class EvalEmptyAnomalyQueryService : IAnomalyQueryService
    {
        public Task<IReadOnlyList<ActiveAnomalySummary>> GetActiveAnomaliesAsync(Guid tenantId, string role, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ActiveAnomalySummary>>(Array.Empty<ActiveAnomalySummary>());
    }

    private sealed class EvalNoOpApprovalQueueService : IApprovalQueueService
    {
        public Task<Result<Guid>> CreateProposalAsync(CreateProposalRequest request, CancellationToken ct = default)
            => Task.FromResult(Result<Guid>.Success(Guid.NewGuid()));
    }

    private sealed class EvalUnlimitedQuotaService : IQuotaService
    {
        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(true, long.MaxValue, 0, 0.0));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed record EvalCase(
        string Id,
        string Category,
        string Role,
        string QuestionVi,
        bool ExpectHit = false,
        string? ExpectedDocumentFile = null,
        string? ExpectedAccessLevel = null,
        IReadOnlyList<string>? ExpectedKeywords = null,
        string? ExpectedDirective = null,
        string? CandidateSql = null,
        bool ExpectAllowed = false,
        int MinRows = 0,
        IReadOnlyList<string>? ForbiddenColumns = null,
        string? ExpectedAnyColumn = null);

    private sealed record EvalCaseResult(
        string Id,
        string Category,
        string Role,
        bool Passed,
        long LatencyMs,
        string Detail);
}
