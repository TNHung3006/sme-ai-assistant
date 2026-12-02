using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.SemanticKernel;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.IntegrationTests.AiAgent;

public sealed class CopilotSseEndpointTests
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/backend/SmeAssistant.sln.");
    }

    [Fact]
    public async Task CopilotStreamEndpoint_EmitsTypedSseEvents_AndPersistsChatMessage()
    {
        var scriptedLlm = new ScriptedCopilotLlmClient(ScriptedMode.FullRichTurn);
        await using var app = new CopilotTestFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(scriptedLlm);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Copilot Rich Alpha", "copilot-rich-alpha");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // Seed ERP data + ready document so all tools return real data
        await SeedSalesOrderForTenantAsync(app, tenant.TenantId, tenant.OwnerUserId, 25_000_000m);
        var doc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "sales-policy.docx",
            BuildDocxBytes("Chính sách bán hàng", "CHINHSACH2026 chiết khấu thanh toán sớm 5%."),
            "Chính sách bán hàng", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);

        var sessionResp = await ownerClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Phân tích Q1" });
        Assert.Equal(HttpStatusCode.Created, sessionResp.StatusCode);
        var session = (await sessionResp.Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var sseEvents = await SendStreamAndParseSseAsync(
            ownerClient,
            $"/api/v1/copilot/sessions/{session.Id}/messages/stream",
            new { message = "Xem chính sách CHINHSACH2026, doanh thu, vẽ biểu đồ và tạo đề xuất" });

        Assert.Contains(sseEvents, e => e.Event == "status");
        Assert.Contains(sseEvents, e => e.Event == "citations");
        Assert.Contains(sseEvents, e => e.Event == "table_and_sql");
        Assert.Contains(sseEvents, e => e.Event == "chart");
        Assert.Contains(sseEvents, e => e.Event == "proposal");
        Assert.Contains(sseEvents, e => e.Event == "token");
        Assert.Equal("done", sseEvents.Last().Event);

        var citationsEvt = sseEvents.First(e => e.Event == "citations");
        using (var citDoc = JsonDocument.Parse(citationsEvt.Data))
        {
            var citationsArr = citDoc.RootElement.GetProperty("citations");
            Assert.True(citationsArr.GetArrayLength() >= 1);
            Assert.Equal(doc.Id, citationsArr[0].GetProperty("documentId").GetGuid());
        }

        var tableEvt = sseEvents.First(e => e.Event == "table_and_sql");
        using (var tblDoc = JsonDocument.Parse(tableEvt.Data))
        {
            Assert.Equal(1, tblDoc.RootElement.GetProperty("rowCount").GetInt32());
            Assert.False(tblDoc.RootElement.GetProperty("wasTruncated").GetBoolean());
        }

        var chartEvt = sseEvents.First(e => e.Event == "chart");
        using (var chartDoc = JsonDocument.Parse(chartEvt.Data))
        {
            Assert.Equal("bar", chartDoc.RootElement.GetProperty("chartType").GetString());
        }

        var proposalEvt = sseEvents.First(e => e.Event == "proposal");
        using (var propDoc = JsonDocument.Parse(proposalEvt.Data))
        {
            Assert.Equal("PendingApproval", propDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("CreatePurchaseRequest", propDoc.RootElement.GetProperty("actionType").GetString());
        }

        // Verify persisted chat history
        var historyResp = await ownerClient.GetAsync($"/api/v1/copilot/sessions/{session.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, historyResp.StatusCode);
        var messages = (await historyResp.Content.ReadFromJsonAsync<List<ChatMessageDto>>(JsonWebOptions))!;

        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0].Role);
        Assert.Equal("assistant", messages[1].Role);
        Assert.NotEmpty(messages[1].Citations);
        Assert.NotNull(messages[1].TableAndSql);
        Assert.NotNull(messages[1].ChartSpec);
        Assert.NotNull(messages[1].Proposal);
    }

    [Fact]
    public async Task GetChatHistory_AppliesLiveCitationRedactionBeforeReturningMessages()
    {
        const string expectedRedactedMessage = "[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]";

        var scriptedLlm = new ScriptedCopilotLlmClient(ScriptedMode.RagOnlyTurn);
        await using var app = new CopilotTestFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(scriptedLlm);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Copilot Redact Alpha", "copilot-redact-alpha");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.Sales1Token);

        // 1. Owner uploads a Sales-accessible document
        var doc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "sales-secret-later.docx",
            BuildDocxBytes("Bảng giá đại lý", "GIADAILY2026 mức chiết khấu nội bộ cho nhân viên kinh doanh."),
            "Bảng giá đại lý", DocumentTypes.Policy, DocumentAccessLevels.Sales);

        // 2. SalesStaff creates a chat session and asks Copilot -> receives unredacted citation
        var sessionResp = await salesClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Hỏi bảng giá" });
        Assert.Equal(HttpStatusCode.Created, sessionResp.StatusCode);
        var session = (await sessionResp.Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var sseEvents = await SendStreamAndParseSseAsync(
            salesClient,
            $"/api/v1/copilot/sessions/{session.Id}/messages/stream",
            new { message = "Tra cứu GIADAILY2026" });
        Assert.Contains(sseEvents, e => e.Event == "citations");

        // Before tightening: SalesStaff history shows real citation
        var beforeResp = await salesClient.GetAsync($"/api/v1/copilot/sessions/{session.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, beforeResp.StatusCode);
        var beforeMessages = (await beforeResp.Content.ReadFromJsonAsync<List<ChatMessageDto>>(JsonWebOptions))!;
        var beforeCitation = Assert.Single(beforeMessages[1].Citations);
        Assert.False(beforeCitation.IsRedacted);
        Assert.Equal(doc.FileName, beforeCitation.FileName);

        // 3. Owner tightens ACL to ExecutiveConfidential
        var patchResp = await ownerClient.PatchAsJsonAsync(
            $"/api/v1/documents/{doc.Id}/access-level",
            new { accessLevel = DocumentAccessLevels.ExecutiveConfidential });
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        // 4. SalesStaff reloads chat history -> live citation redaction MUST mask excerpt and downloadUrl!
        var afterResp = await salesClient.GetAsync($"/api/v1/copilot/sessions/{session.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, afterResp.StatusCode);
        var afterMessages = (await afterResp.Content.ReadFromJsonAsync<List<ChatMessageDto>>(JsonWebOptions))!;
        var afterCitation = Assert.Single(afterMessages[1].Citations);

        Assert.True(afterCitation.IsRedacted);
        Assert.Equal(expectedRedactedMessage, afterCitation.Excerpt);
        Assert.Null(afterCitation.DownloadUrl);
        Assert.Equal("[Đã ẩn]", afterCitation.FileName);
    }

    [Fact]
    public async Task ChatSessions_EnforceUserAndTenantIsolation_AndRlsPolicies()
    {
        var scriptedLlm = new ScriptedCopilotLlmClient(ScriptedMode.TextOnlyTurn);
        await using var app = new CopilotTestFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(scriptedLlm);
        });
        await app.InitializeAsync();

        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Isolation Alpha", "iso-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Isolation Beta", "iso-beta");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var salesAClient = app.CreateAuthorizedClient(tenantA.Sales1Token);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        // Owner A creates session & chats
        var sAResp = await ownerAClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Owner A Secret Chat" });
        Assert.Equal(HttpStatusCode.Created, sAResp.StatusCode);
        var sessionA = (await sAResp.Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        await SendStreamAndParseSseAsync(
            ownerAClient,
            $"/api/v1/copilot/sessions/{sessionA.Id}/messages/stream",
            new { message = "Báo cáo mật" });

        // SalesStaff in SAME Tenant A cannot list, read, or stream into Owner A's session
        var salesList = (await (await salesAClient.GetAsync("/api/v1/copilot/sessions"))
            .Content.ReadFromJsonAsync<List<ChatSessionDto>>(JsonWebOptions))!;
        Assert.DoesNotContain(salesList, s => s.Id == sessionA.Id);

        var salesGetMsgs = await salesAClient.GetAsync($"/api/v1/copilot/sessions/{sessionA.Id}/messages");
        Assert.Equal(HttpStatusCode.NotFound, salesGetMsgs.StatusCode);

        var salesPostStream = await salesAClient.PostAsJsonAsync(
            $"/api/v1/copilot/sessions/{sessionA.Id}/messages/stream",
            new { message = "Attempt hijack" });
        Assert.Equal(HttpStatusCode.NotFound, salesPostStream.StatusCode);

        // Owner in Tenant B cannot list, read, or stream into Owner A's session
        var ownerBList = (await (await ownerBClient.GetAsync("/api/v1/copilot/sessions"))
            .Content.ReadFromJsonAsync<List<ChatSessionDto>>(JsonWebOptions))!;
        Assert.DoesNotContain(ownerBList, s => s.Id == sessionA.Id);

        var ownerBGetMsgs = await ownerBClient.GetAsync($"/api/v1/copilot/sessions/{sessionA.Id}/messages");
        Assert.Equal(HttpStatusCode.NotFound, ownerBGetMsgs.StatusCode);

        // Verify 02_rls_policies.sql enforces ENABLE + FORCE ROW LEVEL SECURITY + grants/revokes for chat_sessions and chat_messages
        var rlsPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        var rlsSql = File.ReadAllText(rlsPath);

        foreach (var table in new[] { "chat_sessions", "chat_messages" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+tenant_isolation_{table}\s+ON\s+{table}", RegexOptions.IgnoreCase), rlsSql);
        }

        Assert.Matches(new Regex(@"GRANT\s+SELECT,\s*INSERT,\s*UPDATE,\s*DELETE\s+ON\s+chat_sessions,\s*chat_messages\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), rlsSql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+chat_sessions,\s*chat_messages\s+FROM\s+ai_connector,\s*ai_ro_owner,\s*ai_ro_accountant,\s*ai_ro_warehouse,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase), rlsSql);
    }

    [Fact]
    public async Task CopilotStreamEndpoint_WhenLlmThrowsMidStream_EmitsErrorSseEventInsteadOfCrashing()
    {
        var failingLlm = new MidStreamFailingLlmClient();
        await using var app = new CopilotTestFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(failingLlm);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Copilot Error Alpha", "copilot-error-alpha");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var sessionResp = await ownerClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Stream Failure Test" });
        Assert.Equal(HttpStatusCode.Created, sessionResp.StatusCode);
        var session = (await sessionResp.Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var sseEvents = await SendStreamAndParseSseAsync(
            ownerClient,
            $"/api/v1/copilot/sessions/{session.Id}/messages/stream",
            new { message = "Thử nghiệm lỗi giữa chừng" });

        Assert.Contains(sseEvents, e => e.Event == "status");
        Assert.Contains(sseEvents, e => e.Event == "token");
        var errorEvt = Assert.Single(sseEvents, e => e.Event == "error");
        using var errDoc = JsonDocument.Parse(errorEvt.Data);
        Assert.Equal("STREAM_FAILED", errDoc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(errDoc.RootElement.GetProperty("message").GetString()));
    }

    private enum ScriptedMode
    {
        FullRichTurn,
        RagOnlyTurn,
        TextOnlyTurn
    }

    private sealed class MidStreamFailingLlmClient : IAgentLlmClient
    {
        public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
            IReadOnlyList<AgentLlmMessage> messages,
            Kernel kernel,
            bool allowToolCalls,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new AgentLlmStreamChunk(TextDelta: "Đang bắt đầu phản hồi...", ModelName: "failing-test-llm");
            await Task.Yield();
            throw new HttpRequestException("Upstream LLM gateway 502 Bad Gateway");
        }
    }

    private sealed class ScriptedCopilotLlmClient : IAgentLlmClient
    {
        private readonly ScriptedMode _mode;

        public ScriptedCopilotLlmClient(ScriptedMode mode) => _mode = mode;

        public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
            IReadOnlyList<AgentLlmMessage> messages,
            Kernel kernel,
            bool allowToolCalls,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var toolResponsesCount = messages.Count(m => m.Role == "tool");

            if (_mode == ScriptedMode.FullRichTurn && allowToolCalls)
            {
                if (toolResponsesCount == 0)
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_rag",
                            "SearchInternalDocuments",
                            "search_internal_documents",
                            new Dictionary<string, object?> { ["query"] = "CHINHSACH2026", ["topK"] = 4 })
                    ]);
                    yield break;
                }

                if (toolResponsesCount == 1)
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_sql",
                            "QueryBusinessMetrics",
                            "query_business_metrics",
                            new Dictionary<string, object?>
                            {
                                ["naturalQuestion"] = "Tổng doanh thu",
                                ["sql"] = "SELECT order_date, total_revenue FROM vw_revenue_daily"
                            })
                    ]);
                    yield break;
                }

                if (toolResponsesCount == 2)
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_chart",
                            "BuildChartSpec",
                            "build_chart_spec",
                            new Dictionary<string, object?>
                            {
                                ["chartType"] = "bar",
                                ["title"] = "Doanh thu theo ngày",
                                ["xAxis"] = new List<string> { "2026-03-01" },
                                ["series"] = new List<ChartSeriesItem> { new("Doanh thu", [25_000_000]) },
                                ["unitFormat"] = "VND"
                            })
                    ]);
                    yield break;
                }

                if (toolResponsesCount == 3)
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_proposal",
                            "CreateActionProposal",
                            "create_action_proposal",
                            new Dictionary<string, object?>
                            {
                                ["actionType"] = "CreatePurchaseRequest",
                                ["title"] = "Đề xuất nhập bổ sung hàng",
                                ["summary"] = "Tạo đề xuất nhập kho dựa trên tốc độ bán hàng",
                                ["payloadJson"] = """{"sku":"SKU-01","qty":20}"""
                            })
                    ]);
                    yield break;
                }
            }
            else if (_mode == ScriptedMode.RagOnlyTurn && allowToolCalls && toolResponsesCount == 0)
            {
                yield return new AgentLlmStreamChunk(ToolCalls:
                [
                    new AgentToolCallRequest(
                        "call_rag_only",
                        "SearchInternalDocuments",
                        "search_internal_documents",
                        new Dictionary<string, object?> { ["query"] = "GIADAILY2026", ["topK"] = 4 })
                ]);
                yield break;
            }

            yield return new AgentLlmStreamChunk(
                TextDelta: "Đây là kết quả phân tích ",
                PromptTokens: 120,
                CompletionTokens: 15,
                ModelName: "scripted-test-llm");
            yield return new AgentLlmStreamChunk(
                TextDelta: "dựa trên dữ liệu nội bộ.",
                PromptTokens: 0,
                CompletionTokens: 15,
                ModelName: "scripted-test-llm");

            await Task.CompletedTask;
        }
    }

    private sealed record SseFrame(string Event, string Data);

    private static async Task<List<SseFrame>> SendStreamAndParseSseAsync(
        HttpClient client,
        string url,
        object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var raw = await response.Content.ReadAsStringAsync();
        var frames = new List<SseFrame>();
        var blocks = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        foreach (var block in blocks)
        {
            string? eventName = null;
            var dataBuilder = new StringBuilder();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (dataBuilder.Length > 0)
                    {
                        dataBuilder.Append('\n');
                    }
                    dataBuilder.Append(line["data:".Length..].TrimStart());
                }
            }

            if (!string.IsNullOrWhiteSpace(eventName))
            {
                frames.Add(new SseFrame(eventName, dataBuilder.ToString()));
            }
        }

        return frames;
    }

    private static async Task SeedSalesOrderForTenantAsync(
        CopilotTestFactory app,
        Guid tenantId,
        Guid salesRepId,
        decimal totalAmount)
    {
        using var scope = app.Services.CreateScope();
        var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
        await erpDb.ExecuteInTenantTransactionAsync(tenantId, async ct =>
        {
            var warehouse = new Warehouse { TenantId = tenantId, Code = "WH-MAIN", Name = "Kho chính", IsDefault = true };
            var customer = new Customer { TenantId = tenantId, Code = "CUS-01", Name = "Khách hàng Alpha" };
            erpDb.Warehouses.Add(warehouse);
            erpDb.Customers.Add(customer);
            erpDb.SalesOrders.Add(new SalesOrder
            {
                TenantId = tenantId,
                OrderNo = "SO-001",
                OrderDate = new DateOnly(2026, 3, 1),
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                SalesRepId = salesRepId,
                Status = SalesOrderStatuses.Completed,
                Origin = OrderOrigins.BuiltInErp,
                Subtotal = totalAmount,
                TotalAmount = totalAmount,
                TotalCost = totalAmount * 0.6m
            });
            await erpDb.SaveChangesAsync(ct);
            return true;
        });
    }

    private static async Task<DocumentDto> UploadAndIndexDocxAsync(
        CopilotTestFactory app,
        Guid tenantId,
        HttpClient client,
        string fileName,
        byte[] docxBytes,
        string title,
        string docType,
        string accessLevel)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(docxBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(DocumentUploadLimits.DocxMimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(docType), "docType");
        form.Add(new StringContent(accessLevel), "accessLevel");
        form.Add(new StringContent("false"), "forceVisionOcr");

        var resp = await client.PostAsync("/api/v1/documents", form);
        resp.EnsureSuccessStatusCode();
        var doc = (await resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;

        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
        await job.ExecuteAsync(tenantId, doc.Id, CancellationToken.None);
        return doc;
    }

    private static byte[] BuildDocxBytes(string heading, string body)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body());
            var docBody = mainPart.Document.Body!;
            docBody.AppendChild(new Paragraph(
                new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                new Run(new Text(heading))));
            foreach (var line in body.Split('\n'))
            {
                docBody.AppendChild(new Paragraph(new Run(new Text(line))));
            }
            mainPart.Document.Save();
        }
        return ms.ToArray();
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        string Sales1Token);

    private sealed class CopilotTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_copilot_test_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_copilot_files_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private readonly Action<IServiceCollection>? _configureTestServices;
        private string? _adminToken;

        public CopilotTestFactory(Action<IServiceCollection>? configureTestServices = null)
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
            _configureTestServices = configureTestServices;
        }

        public async Task InitializeAsync()
        {
            await using var setupConn = new SqliteConnection(_connectionString);
            await setupConn.OpenAsync();
            await using (var walCmd = setupConn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            using var scope = Services.CreateScope();
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await identityDb.Database.EnsureCreatedAsync();

            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var ragDb = scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>();
            await ragDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public async Task<TenantRoleBundle> BootstrapTenantWithAllRolesAsync(string name, string slug)
        {
            _adminToken ??= await EnsureAdminTokenAsync();

            using var adminClient = CreateAuthorizedClient(_adminToken);
            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply@{slug}.vn",
                monthlyTokenQuota = 1_000_000L,
                ownerEmail = $"owner@{slug}.vn",
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var sales1Token = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales1@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales One");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.User.Id,
                ownerAuth.AccessToken,
                sales1Token);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "copilot-platform-admin@sme.local";
            const string adminPass = "AdminPass123!";

            using (var scope = Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                if (!await db.Users.AnyAsync(u => u.Email == adminEmail))
                {
                    db.Users.Add(new User
                    {
                        Email = adminEmail,
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword(adminPass),
                        FullName = "Platform Root",
                        SystemRole = SystemRoles.PlatformAdmin,
                        IsActive = true
                    });
                    await db.SaveChangesAsync();
                }
            }

            using var client = CreateClient();
            var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = adminEmail,
                password = adminPass
            });
            loginResp.EnsureSuccessStatusCode();
            return (await loginResp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!.AccessToken;
        }

        private static async Task<string> InviteAndAcceptAsync(
            HttpClient ownerClient,
            HttpClient anonClient,
            string email,
            string role,
            string fullName)
        {
            var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new { email, role });
            inviteResp.EnsureSuccessStatusCode();
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>(JsonWebOptions))!;
            var auth = await AcceptInvitationAsync(anonClient, invite.InviteToken, fullName);
            return auth.AccessToken;
        }

        private static async Task<AuthResponse> AcceptInvitationAsync(HttpClient anonClient, string token, string fullName)
        {
            var resp = await anonClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
            {
                token,
                password = "MemberPass123!",
                fullName
            });
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Hangfire:EnableServer"] = "false",
                    ["DocumentStorage:Provider"] = "Local",
                    ["DocumentStorage:RootPath"] = _storagePath,
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient>(new NoOpBackgroundJobClient());
                _configureTestServices?.Invoke(services);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            if (Directory.Exists(_storagePath))
            {
                Directory.Delete(_storagePath, recursive: true);
            }
        }
    }

    private sealed class NoOpBackgroundJobClient : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => Guid.NewGuid().ToString("N");
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}
