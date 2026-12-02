# Hệ Thống Trợ Lý Quản Trị & Tự Động Hóa Nghiệp Vụ Cho SMEs (AI Agent + RAG) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Xây dựng hoàn chỉnh hệ thống Multi-tenant SME Management + AI Agent + Hybrid RAG + Text-to-SQL an toàn + Cảnh báo bất thường + Hàng đợi phê duyệt (Human-in-the-Loop) sẵn sàng triển khai production.

**Architecture:** Modular Monolith thuần ASP.NET Core (.NET 8 LTS) gồm 5 module độc lập (`IdentityTenancy`, `ErpCore`, `DocumentRag`, `AiAgent`, `AnomalyAutomation`) dùng chung một PostgreSQL 16+ (`pgvector`, `pg_trgm`, `unaccent`, `FORCE ROW LEVEL SECURITY`) với 4 read-only DB roles cho Text-to-SQL, Hangfire cho xử lý nền/lịch định kỳ, MinIO/S3 cho tài liệu gốc, Redis cho rate limit/SignalR, và React 18 TypeScript SPA cho giao diện.

**Tech Stack:** .NET 8 LTS, ASP.NET Core, EF Core 8 (`Npgsql`, `Pgvector.EntityFrameworkCore`), Dapper, Microsoft.Extensions.AI, Microsoft.SemanticKernel, Hangfire (PostgreSQL), Serilog, OpenTelemetry, UglyToad.PdfPig, DocumentFormat.OpenXml, ClosedXML, QuestPDF, PostgreSQL 16+, MinIO, Redis, React 18, TypeScript, Vite, TailwindCSS, shadcn/ui, TanStack Query, Apache ECharts, PDF.js, xUnit, Testcontainers.PostgreSql.

**Spec:** `docs/superpowers/specs/2026-12-02-sme-ai-assistant-design.md`

---

## Global Constraints

- **Runtime & DB floors:** `.NET 8 LTS`, `PostgreSQL 16+` với extensions `vector` (`pgvector`), `pg_trgm`, `unaccent`; `React 18 + TypeScript + Vite`.
- **Multi-tenant DB isolation:** Mọi bảng tenant-scoped bắt buộc có `tenant_id UUID NOT NULL`, bật cả `ENABLE ROW LEVEL SECURITY` và `FORCE ROW LEVEL SECURITY` với policy `tenant_id = current_setting('app.current_tenant_id')::uuid`. Không bao giờ nhận `tenant_id` từ request body/query client.
- **PostgreSQL roles:** `app_rw_role` (ERP CRUD), `analytics_view_owner` (phi-superuser, `NOBYPASSRLS`, sở hữu toàn bộ `vw_analytics_*`), `ai_connector` (member của 4 role sau, không có quyền bảng nào), và 4 role chỉ đọc `ai_ro_owner`, `ai_ro_accountant`, `ai_ro_warehouse`, `ai_ro_sales` (0 quyền bảng gốc, chỉ `SELECT` trên View đúng vai trò).
- **Analytical Views:** Mọi `vw_analytics_*` tạo với `security_invoker = false` và `security_barrier = true`.
- **Auth & RBAC:** JWT Access Token = `15 phút`, Refresh Token = rotating `HttpOnly Cookie`, mật khẩu băm `Argon2id`/`BCrypt`, lời mời Workspace hết hạn sau `72 giờ`. Hệ thống có `PlatformAdmin` (`users.system_role`) và 4 vai trò SME (`Owner`, `Accountant`, `WarehouseManager`, `SalesStaff`); không mở public signup.
- **Document & RAG limits:** Chỉ chấp nhận `.pdf`, `.docx` tối đa `25MB/file`; vector `1536` chiều; chunk `500–800 tokens`, overlap `100 tokens`; 5 mức ACL: `PublicInternal`, `Sales`, `Warehouse`, `Finance`, `ExecutiveConfidential`.
- **Agent & Text-to-SQL limits:** Tối đa `5` vòng tool-call/lượt, `LIMIT 200` dòng, `statement_timeout = '5000ms'`, tối đa `1` lần tự sửa SQL; nội dung RAG/DB bọc trong `<internal_document_context>...</internal_document_context>`.
- **Approvals & Alerts:** Đề xuất hết hạn sau `7 ngày`; cảnh báo hỗ trợ snooze `7 ngày` và chống trùng bằng `dedup_key`; bộ quét bất thường & bản nháp mặc định chạy tất định (không phụ thuộc LLM/token).
- **Quota & Email:** Cảnh báo quota token ở `80%` và `100%` (chặn mềm Chat/Vision/Embedding -> `PausedQuota`); gửi email khách hàng dùng hạ tầng chung nền tảng với `Reply-To` = `tenants.reply_to_email`.
- **Ngôn ngữ & Thời gian:** Giao diện, prompt và semantic layer ưu tiên tiếng Việt; lưu UTC trong DB, hiển thị và chạy lịch quét theo `tenants.timezone`.

## Review Focus

1. **Vượt rào SQL/RBAC hoặc dùng JWT cũ sau khi bị thu hồi quyền:** `SalesStaff` gửi prompt-injection tạo CTE/comment đọc bảng `users` hoặc `vw_profit_margin`, hoặc dùng JWT cũ sau khi bị hạ quyền/khóa tài khoản -> bị chặn bởi cả Static Guardrail, `ai_ro_sales` và kiểm tra membership hoạt động. *(Pinned in Task 2 & Task 9)*
2. **Tranh chấp trừ tồn kho đồng thời & phát lại (replay) batch đồng bộ ngoài:** Hai `SalesStaff` xác nhận đơn cho 5 sản phẩm cuối cùng lúc (`BuiltInErp`), hoặc POS ngoài gửi lặp `/api/v1/sync/orders` -> `BuiltInErp` không bao giờ cho tồn âm, còn `ExternalSync` idempotent theo `external_ref_id` và tuyệt đối không trừ tồn kho. *(Pinned in Task 4 & Task 14)*
3. **PDF mã hóa/hỏng & cạn quota token giữa lúc lập chỉ mục:** Người dùng tải PDF đặt mật khẩu/lỗi định dạng, hoặc tải PDF scan khi tenant đạt `100%` quota -> file hỏng chuyển `Failed` với `error_message` tiếng Việt (không làm sập worker), còn hết quota chuyển `PausedQuota` và tự tiếp tục khi được nâng quota. *(Pinned in Task 6 & Task 15)*
4. **Siết quyền ACL hoặc xóa mềm tài liệu có trích dẫn trong lịch sử chat cũ:** `Owner` đổi tài liệu từ `PublicInternal` sang `ExecutiveConfidential` hoặc xóa mềm -> khi `SalesStaff` mở lại phiên chat cũ, trích dẫn & link tải phải bị che thành `[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]`. *(Pinned in Task 7)*
5. **Bấm duyệt song song (double-click) hoặc Hangfire retry gửi trùng email khách hàng:** Hai người bấm duyệt cùng lúc trên `SendDebtReminderEmail` hoặc Hangfire chạy lại sau timeout mạng -> cập nhật trạng thái nguyên tử (`PendingApproval -> Approved`) + idempotency guard đảm bảo chỉ gửi tối đa **1 email**. *(Pinned in Task 12)*

---

## File Structure & Decomposition

- `database/scripts/`: `01_extensions_and_roles.sql`, `02_rls_policies.sql`, `03_analytical_views.sql`
- `database/seed/`: `seed_demo_tenants.sql`, mẫu `.pdf`/`.docx` demo
- `infra/`: `docker-compose.yml`, `Dockerfile.backend`, `Dockerfile.frontend`, `.env.example`
- `src/backend/SmeAssistant.SharedKernel/`: `ITenantContext`, `Result<T>`, `TenantScopedEntity`, `IAuditWriter`, `IQuotaService`, `INotificationDispatcher`, `DbSessionContextInterceptor`
- `src/backend/Modules/IdentityTenancy/`: Auth, `PlatformAdmin`, Workspaces, Invitations, 4-Role Policies, API Sync Keys
- `src/backend/Modules/ErpCore/`: Catalog, Warehouses, Customers/Suppliers, Contracts, SalesOrders (`BuiltInErp`/`ExternalSync`), Invoices, PurchaseRequests, GoodsReceipts, 2-Step Excel Import, Sync API
- `src/backend/Modules/DocumentRag/`: MinIO Storage, Versioning/ACL, `IDocumentParser` (`PdfPig`/`OpenXml`/Vision fallback), `TextChunker`, `HybridRagSearchService`, `CitationRedactionService`
- `src/backend/Modules/AiAgent/`: `StaticSqlGuardrail`, `SafeTextToSqlExecutor`, `SemanticViewRegistry`, 5 Semantic Kernel Plugins, `AgentOrchestrator` (SSE), `ChatHistoryService`
- `src/backend/Modules/AnomalyAutomation/`: `ApprovalQueueService`, 4 `IActionHandler`s, `SharedEmailSender`, `AuditLogWriter`, 5 Deterministic Hangfire Scanners, `AlertsHub` (SignalR)
- `src/backend/SmeAssistant.Api/`: DI composition, Middleware (`TenantContext`, Rate Limit, Exception), Endpoints, Hangfire Dashboard (`PlatformAdmin`-only), Swagger
- `src/frontend/src/`: `app/`, `shared/`, `features/{copilot,dashboard,documents,erp,alerts,approvals,settings,platform-admin}`
- `tests/`: `SmeAssistant.UnitTests`, `SmeAssistant.IntegrationTests` (Testcontainers PostgreSQL), `SmeAssistant.AiEval`

---

## Phase 1: Nền Tảng, PlatformAdmin & ERP Khép Kín

### Task 1: Khởi Tạo Solution, Hạ Tầng Docker Compose & Kịch Bản PostgreSQL Nền Tảng

**Files:**
- Create: `src/backend/SmeAssistant.sln`
- Create: `src/backend/SmeAssistant.SharedKernel/SmeAssistant.SharedKernel.csproj`
- Create: `src/backend/SmeAssistant.SharedKernel/Tenancy/ITenantContext.cs`
- Create: `src/backend/SmeAssistant.SharedKernel/Tenancy/TenantScopedEntity.cs`
- Create: `src/backend/SmeAssistant.SharedKernel/Persistence/TenantSessionInterceptor.cs`
- Create: `src/backend/SmeAssistant.SharedKernel/Common/Result.cs`
- Create: `src/backend/SmeAssistant.SharedKernel/Contracts/ModuleContracts.cs`
- Create: `src/backend/SmeAssistant.Api/SmeAssistant.Api.csproj`
- Create: `src/backend/SmeAssistant.Api/Program.cs`
- Create: `database/scripts/01_extensions_and_roles.sql`
- Create: `infra/docker-compose.yml`
- Create: `infra/.env.example`
- Test: `tests/SmeAssistant.IntegrationTests/Infrastructure/PostgresBootstrapTests.cs`

**Interfaces:**
- Consumes: None (foundation task).
- Produces:
  - `ITenantContext` (`Guid? TenantId`, `Guid? UserId`, `string? WorkspaceRole`, `bool IsPlatformAdmin`)
  - `TenantScopedEntity` (`Guid Id`, `Guid TenantId`, `DateTimeOffset CreatedAt`, `DateTimeOffset UpdatedAt`)
  - `TenantSessionInterceptor` (sets `app.current_tenant_id`, `app.current_user_id`, `app.current_role` via `set_config(..., true)` on every opened transaction)
  - `Result<T>` (`bool IsSuccess`, `T? Value`, `string? ErrorCode`, `string? ErrorMessage`)
  - Cross-module contracts in `ModuleContracts.cs`: `IAuditWriter`, `IQuotaService`, `INotificationDispatcher`, `IApprovalQueueService`, `IAnomalyQueryService` (cho phép các module độc lập biên dịch sạch với stub mặc định trước khi module thực thi được nối ở Phase 4–5).
  - PostgreSQL roles: `app_rw_role`, `analytics_view_owner` (`NOBYPASSRLS`), `ai_connector`, `ai_ro_owner`, `ai_ro_accountant`, `ai_ro_warehouse`, `ai_ro_sales`.

- [ ] **Step 1: Tạo khung solution `.NET 8`, `docker-compose.yml` (PostgreSQL 16 `pgvector/pgvector:pg16`, MinIO, Redis, Mailpit) và `.env.example`**

Tạo `SmeAssistant.sln`, các project `SmeAssistant.SharedKernel`, `SmeAssistant.Api`, `SmeAssistant.UnitTests`, `SmeAssistant.IntegrationTests` và file cấu hình Docker Compose có healthcheck cho Postgres/MinIO/Redis.

- [ ] **Step 2: Viết integration test kiểm chứng bootstrap PostgreSQL (`PostgresBootstrapTests.cs`)**

```csharp
[Fact]
public async Task BootstrapScript_CreatesExtensionsAndNonSuperuserRoles()
{
    // Assert extensions vector, pg_trgm, unaccent exist in pg_extension
    // Assert roles app_rw_role, analytics_view_owner, ai_connector, ai_ro_owner,
    // ai_ro_accountant, ai_ro_warehouse, ai_ro_sales exist in pg_roles
    // Assert analytics_view_owner has rolsuper = false AND rolbypassrls = false
    // Assert ai_ro_sales has rolsuper = false AND rolbypassrls = false
}
```

- [ ] **Step 3: Chạy test để xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter PostgresBootstrapTests`
Expected: FAIL vì chưa có `01_extensions_and_roles.sql`.

- [ ] **Step 4: Cài đặt `01_extensions_and_roles.sql` và `SmeAssistant.SharedKernel` primitives**

Viết `01_extensions_and_roles.sql` (idempotent `CREATE EXTENSION IF NOT EXISTS`, tạo đầy đủ 7 roles với `NOBYPASSRLS`, `GRANT ai_ro_* TO ai_connector`), cài đặt `ITenantContext`, `TenantScopedEntity`, `Result<T>`, và `TenantSessionInterceptor` dùng `DbTransactionInterceptor`.

- [ ] **Step 5: Chạy test xác nhận PASS và kiểm tra build toàn solution**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter PostgresBootstrapTests`
Expected: PASS (1 passed, 0 failed).

- [ ] **Step 6: Commit**

```bash
git add src/backend database/scripts/01_extensions_and_roles.sql infra tests/SmeAssistant.IntegrationTests
git commit -m "chore: scaffold .NET 8 modular monolith, docker-compose and PostgreSQL roles"
```

---

### Task 2: Module `IdentityTenancy` — Auth JWT/Refresh, `PlatformAdmin`, Workspace Invitations, 4-Role RBAC & `FORCE RLS`

**Files:**
- Create: `src/backend/Modules/IdentityTenancy/IdentityTenancy.csproj`
- Create: `src/backend/Modules/IdentityTenancy/Domain/Tenant.cs`
- Create: `src/backend/Modules/IdentityTenancy/Domain/User.cs`
- Create: `src/backend/Modules/IdentityTenancy/Domain/TenantMembership.cs`
- Create: `src/backend/Modules/IdentityTenancy/Domain/TenantInvitation.cs`
- Create: `src/backend/Modules/IdentityTenancy/Domain/RefreshToken.cs`
- Create: `src/backend/Modules/IdentityTenancy/Persistence/IdentityDbContext.cs`
- Create: `src/backend/Modules/IdentityTenancy/Services/AuthService.cs`
- Create: `src/backend/Modules/IdentityTenancy/Services/PlatformAdminService.cs`
- Create: `src/backend/Modules/IdentityTenancy/Services/WorkspaceMemberService.cs`
- Create: `src/backend/SmeAssistant.Api/Middleware/TenantContextMiddleware.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/AuthEndpoints.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/PlatformAdminEndpoints.cs`
- Create: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.IntegrationTests/IdentityTenancy/AuthAndTenantIsolationTests.cs`

**Interfaces:**
- Consumes: `ITenantContext`, `TenantSessionInterceptor`, `Result<T>` (Task 1).
- Produces:
  - `IAuthService`: `LoginAsync`, `RefreshAsync`, `SwitchTenantAsync(Guid userId, Guid targetTenantId)`, `AcceptInvitationAsync(string token, string password, string fullName)`
  - `IPlatformAdminService`: `ProvisionTenantAsync(ProvisionTenantRequest)`, `UpdateTenantQuotaAsync(Guid tenantId, long monthlyTokenQuota)`, `SetTenantActiveAsync(Guid tenantId, bool isActive)`
  - `IWorkspaceMemberService`: `InviteMemberAsync(Guid tenantId, string email, WorkspaceRole role)` (expiry = `72h`), `UpdateMemberRoleAsync`, `RevokeMemberAsync`
  - Authorization policies: `PlatformAdminOnly`, `OwnerOnly`, `FinanceAccess`, `WarehouseAccess`, `SalesAccess`
  - Middleware `TenantContextMiddleware`: xác thực JWT (`15m`), kiểm tra live `tenant_memberships.status == Active` và `tenants.is_active == true` (cache ngắn / invalidate khi đổi quyền), điền `ITenantContext`.

- [ ] **Step 1: Viết integration tests cho Auth, PlatformAdmin, Invitations, Switch-Tenant và Review Focus #1 (stale JWT sau khi thu hồi quyền)**

```csharp
[Fact] public async Task PlatformAdmin_ProvisionTenant_SeedsDefaultWarehouseAndOwnerInvite();
[Fact] public async Task Owner_InviteAndAccept_Respects72HourExpiryAndSwitchTenantReissuesJwt();
[Fact] public async Task RevokedOrDemotedMember_WithUnexpiredJwt_IsRejectedImmediately(); // Review Focus #1
[Fact] public async Task ForceRls_PreventsCrossTenantReadEvenWithoutWhereClause();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter AuthAndTenantIsolationTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `IdentityTenancy` entities, EF Core migration, `02_rls_policies.sql`, Services, Middleware và Endpoints**

Triển khai JWT `15 phút` + rotating HttpOnly Refresh Token cookie, Argon2id/BCrypt password hasher, `TenantContextMiddleware` kiểm tra live membership/role status, `POST /api/v1/admin/tenants` (`PlatformAdminOnly`), khóa Hangfire Dashboard bằng `IDashboardAuthorizationFilter` (`PlatformAdminOnly`), `POST /api/v1/auth/switch-tenant`, và policy `ENABLE + FORCE ROW LEVEL SECURITY` trên các bảng tenant-scoped.

- [ ] **Step 4: Chạy test xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter AuthAndTenantIsolationTests`
Expected: PASS (4 passed, 0 failed).

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/IdentityTenancy src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests/SmeAssistant.IntegrationTests
git commit -m "feat(identity): add PlatformAdmin provisioning, 4-role RBAC, invitations and FORCE RLS"
```

---

### Task 3: Module `ErpCore` — Danh Mục Sản Phẩm, Kho, Khách Hàng, Nhà Cung Cấp, Hợp Đồng & Ẩn Trường Theo Vai Trò

**Files:**
- Create: `src/backend/Modules/ErpCore/ErpCore.csproj`
- Create: `src/backend/Modules/ErpCore/Domain/Warehouse.cs`
- Create: `src/backend/Modules/ErpCore/Domain/Product.cs`
- Create: `src/backend/Modules/ErpCore/Domain/InventoryBalance.cs`
- Create: `src/backend/Modules/ErpCore/Domain/InventoryTransaction.cs`
- Create: `src/backend/Modules/ErpCore/Domain/Customer.cs`
- Create: `src/backend/Modules/ErpCore/Domain/Supplier.cs`
- Create: `src/backend/Modules/ErpCore/Domain/Contract.cs`
- Create: `src/backend/Modules/ErpCore/Persistence/ErpDbContext.cs`
- Create: `src/backend/Modules/ErpCore/Contracts/ProductDtos.cs`
- Create: `src/backend/Modules/ErpCore/Services/CatalogService.cs`
- Create: `src/backend/Modules/ErpCore/Services/ContractService.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/ErpCatalogEndpoints.cs`
- Modify: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.IntegrationTests/ErpCore/CatalogAndRbacProjectionTests.cs`

**Interfaces:**
- Consumes: `ITenantContext`, `TenantScopedEntity`, `TenantSessionInterceptor`, Auth Policies (Tasks 1–2).
- Produces:
  - `ErpDbContext` với Global Query Filters + `FORCE RLS` cho `warehouses`, `products`, `inventory_balances`, `inventory_transactions`, `customers`, `suppliers`, `contracts`.
  - `ICatalogService`: CRUD products/warehouses/customers/suppliers với projection riêng: ẩn `cost_price` khỏi `WarehouseManager` và `SalesStaff`; `customers` chia sẻ chung trong Workspace.
  - `IContractService`: CRUD contracts có trường `document_id` (nullable FK).

- [ ] **Step 1: Viết integration tests cho CRUD danh mục, phân quyền ẩn `cost_price` và chia sẻ `customers`**

```csharp
[Fact] public async Task GetProducts_AsWarehouseManagerOrSalesStaff_OmitsCostPriceField();
[Fact] public async Task GetCustomers_AsSalesStaff_ReturnsAllWorkspaceCustomersOnlyWithinTenant();
[Fact] public async Task CreateAndListContracts_EnforcesTenantIsolation();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter CatalogAndRbacProjectionTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt Entities, `ErpDbContext`, EF migration, RLS policies, Services và Endpoints**

Bổ sung `02_rls_policies.sql` cho toàn bộ bảng mới, dùng DTO projection riêng (`ProductFinancialDto` cho `Owner`/`Accountant`, `ProductOperationalDto` không có `CostPrice` cho `WarehouseManager`/`SalesStaff`).

- [ ] **Step 4: Chạy test xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter CatalogAndRbacProjectionTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/ErpCore src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests/SmeAssistant.IntegrationTests
git commit -m "feat(erp): add catalog, warehouses, customers, suppliers, contracts and role DTO redaction"
```

---

### Task 4: Module `ErpCore` — Luồng Giao Dịch Khép Kín (Sales Orders, Invoices, Purchase Requests, Goods Receipts)

**Files:**
- Create: `src/backend/Modules/ErpCore/Domain/SalesOrder.cs`
- Create: `src/backend/Modules/ErpCore/Domain/SalesOrderItem.cs`
- Create: `src/backend/Modules/ErpCore/Domain/Invoice.cs`
- Create: `src/backend/Modules/ErpCore/Domain/PurchaseRequest.cs`
- Create: `src/backend/Modules/ErpCore/Domain/GoodsReceipt.cs`
- Create: `src/backend/Modules/ErpCore/Contracts/OrderFulfillmentDto.cs`
- Create: `src/backend/Modules/ErpCore/Services/SalesOrderService.cs`
- Create: `src/backend/Modules/ErpCore/Services/ProcurementService.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/ErpTransactionEndpoints.cs`
- Modify: `src/backend/Modules/ErpCore/Persistence/ErpDbContext.cs`
- Modify: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.IntegrationTests/ErpCore/OrderAndInventoryTransactionTests.cs`

**Interfaces:**
- Consumes: `ErpDbContext`, `Product`, `InventoryBalance`, `InventoryTransaction` (Task 3).
- Produces:
  - `ISalesOrderService`: `CreateDraftAsync`, `ConfirmOrderAsync(Guid orderId)` (snapshot `unit_cost = products.cost_price`, `SELECT ... FOR UPDATE` chống tồn âm, trừ `inventory_balances`, ghi `OUT`, sinh `Invoice`), `CancelOrderAsync(Guid orderId)` (hoàn tồn `IN`, hủy hóa đơn chưa trả), `GetOrdersAsync` (lọc `sales_rep_id` cho `SalesStaff`, trả `OrderFulfillmentDto` ẩn tiền cho `WarehouseManager`).
  - `IProcurementService`: `CreatePurchaseRequestAsync(CreatePrCommand)` (dùng chung cho tạo tay & `CreatePurchaseRequest` ActionHandler), `CreateGoodsReceiptAsync(Guid purchaseRequestId, ReceiveItemsCommand)` (cộng `inventory_balances`, ghi `IN`, cập nhật PR sang `PartiallyReceived`/`Received`).

- [ ] **Step 1: Viết integration tests cho luồng giao dịch, ẩn trường tiền của Kho và Review Focus #2 (tranh chấp trừ tồn kho đồng thời)**

```csharp
[Fact] public async Task ConfirmBuiltInOrder_SnapshotsUnitCost_DeductsStock_AndCreatesUnpaidInvoice();
[Fact] public async Task CancelConfirmedOrder_RestoresStock_AndVoidsUnpaidInvoice();
[Fact] public async Task ConcurrentConfirmOrders_ForLast5Units_AllowsOneAndRejectsOversellWithoutNegativeStock(); // Review Focus #2
[Fact] public async Task GetOrders_AsWarehouseManager_ReturnsFulfillmentDtoWithNoMonetaryFields();
[Fact] public async Task GetOrders_AsSalesStaff_ReturnsOnlyOwnOrders();
[Fact] public async Task GoodsReceipt_FromApprovedPurchaseRequest_IncrementsStockAndMarksPrReceived();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter OrderAndInventoryTransactionTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt Entities, Migrations, RLS policies, `SalesOrderService` (`FOR UPDATE` row lock), `ProcurementService` và Endpoints**

Đảm bảo chỉ `origin == OrderOrigin.BuiltInErp` mới trừ kho/tạo hóa đơn; `ExternalSync` đi qua nhánh ghi thuần không đụng tồn kho.

- [ ] **Step 4: Chạy test xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter OrderAndInventoryTransactionTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/ErpCore src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests/SmeAssistant.IntegrationTests
git commit -m "feat(erp): implement built-in order stock lifecycle, goods receipts and fulfillment redaction"
```

---

### Task 5: Import Excel/CSV 2 Bước & Giao Diện Frontend Giai Đoạn 1 (Auth, PlatformAdmin, ERP Hub)

**Files:**
- Create: `src/backend/Modules/ErpCore/Domain/ImportJob.cs`
- Create: `src/backend/Modules/ErpCore/Services/ExcelImportService.cs`
- Create: `src/backend/Modules/ErpCore/Jobs/ExecuteImportJob.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/ImportEndpoints.cs`
- Create: `src/frontend/package.json`
- Create: `src/frontend/src/app/router.tsx`
- Create: `src/frontend/src/shared/api/apiClient.ts`
- Create: `src/frontend/src/features/platform-admin/TenantsPage.tsx`
- Create: `src/frontend/src/features/erp/ProductsPage.tsx`
- Create: `src/frontend/src/features/erp/OrdersPage.tsx`
- Create: `src/frontend/src/features/erp/ProcurementPage.tsx`
- Create: `src/frontend/src/features/erp/ImportWizardModal.tsx`
- Create: `src/frontend/src/features/settings/MembersPage.tsx`
- Test: `tests/SmeAssistant.IntegrationTests/ErpCore/ExcelImportTests.cs`

**Interfaces:**
- Consumes: `ErpDbContext`, Hangfire, Auth/ERP endpoints (Tasks 1–4).
- Produces:
  - `IExcelImportService`: `PreviewAsync(EntityType, Stream file)` -> trả mapping cột gợi ý + danh sách lỗi nháp (`ImportJob(Status=Previewed)`); `ConfirmAsync(Guid importJobId, ColumnMapping)` -> đẩy Hangfire batch upsert idempotent theo `sku`/`order_no`/`external_ref_id` với `origin = ExternalSync` (không trừ đúp kho).
  - React SPA shell: Login, Workspace Switcher, PlatformAdmin Portal (`/admin`), ERP CRUD + Import Wizard 2 bước, Members Invite page.

- [ ] **Step 1: Viết integration tests cho Import 2 bước (Dry-run preview + idempotent upsert không trừ kho đúp)**

```csharp
[Fact] public async Task ImportOrders_DryRunPreview_ReportsInvalidRowsWithoutWritingDb();
[Fact] public async Task ImportOrders_ConfirmBatch_UpsertsByExternalRefAndSkipsStockDeduction();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ExcelImportTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `ExcelImportService` (`ClosedXML`), Hangfire job và khung Frontend Giai đoạn 1 (`React 18 + Vite + Tailwind + shadcn/ui + TanStack Query`)**

- [ ] **Step 4: Chạy backend tests và kiểm tra build Frontend**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ExcelImportTests`
Run: `npm --prefix src/frontend run build`
Expected: Backend tests PASS; Frontend TypeScript + Vite build succeeds with 0 errors.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/ErpCore src/backend/SmeAssistant.Api src/frontend tests/SmeAssistant.IntegrationTests
git commit -m "feat(phase1): add 2-step Excel import and Phase 1 React frontend shell"
```

---

## Phase 2: Kho Tài Liệu & Hybrid RAG

### Task 6: Module `DocumentRag` — Lưu Trữ MinIO, Versioning, `IDocumentParser` (PdfPig/OpenXml/Vision Fallback) & Hangfire Indexing

**Files:**
- Create: `src/backend/Modules/DocumentRag/DocumentRag.csproj`
- Create: `src/backend/Modules/DocumentRag/Domain/Document.cs`
- Create: `src/backend/Modules/DocumentRag/Domain/DocumentChunk.cs`
- Create: `src/backend/Modules/DocumentRag/Persistence/DocumentRagDbContext.cs`
- Create: `src/backend/Modules/DocumentRag/Abstractions/IDocumentStorage.cs`
- Create: `src/backend/Modules/DocumentRag/Abstractions/IDocumentParser.cs`
- Create: `src/backend/Modules/DocumentRag/Services/MinioDocumentStorage.cs`
- Create: `src/backend/Modules/DocumentRag/Parsing/CompositeDocumentParser.cs`
- Create: `src/backend/Modules/DocumentRag/Services/StructureAwareChunker.cs`
- Create: `src/backend/Modules/DocumentRag/Jobs/IndexDocumentJob.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/DocumentEndpoints.cs`
- Modify: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.UnitTests/DocumentRag/ChunkerAndParserTests.cs`
- Test: `tests/SmeAssistant.IntegrationTests/DocumentRag/DocumentIngestionTests.cs`

**Interfaces:**
- Consumes: `ITenantContext`, `TenantScopedEntity`, Hangfire, MinIO, `IEmbeddingGenerator` / `IChatClient` (`Microsoft.Extensions.AI`), `IQuotaService` stub (Task 1, Task 15).
- Produces:
  - `IDocumentParser`: `Task<ParsedDocument> ParseAsync(Stream content, string mimeType, bool forceVisionOcr, CancellationToken ct)`
  - `IStructureAwareChunker`: `IReadOnlyList<TextChunk> Chunk(ParsedDocument doc, int minTokens = 500, int maxTokens = 800, int overlapTokens = 100)`
  - `DocumentIngestionService`: Upload (`.pdf`/`.docx`, ≤ `25MB`, SHA-256, MinIO key `tenants/{tenant_id}/documents/{document_id}/{file_name}`, versioning `version_group_id` + `version_number` + chuyển bản cũ `is_latest = false` khi bản mới `Ready`, soft-delete `deleted_at`).
  - `IndexDocumentJob`: bóc tách -> chunk -> embed `vector(1536)` + `search_tsv` (`unaccent`) -> `Ready` (hoặc `Failed` / `PausedQuota`).

- [ ] **Step 1: Viết unit & integration tests bao gồm Review Focus #3 (PDF mã hóa/hỏng & versioning)**

```csharp
[Fact] public void Chunker_RespectsHeadingsAndTokenBounds500To800With100Overlap();
[Fact] public async Task UploadNewVersion_MarksPreviousVersionIsLatestFalseOnlyAfterNewVersionIsReady();
[Fact] public async Task IndexDocument_EncryptedOrCorruptPdf_MarksFailedWithVietnameseErrorWithoutCrashingJob(); // Review Focus #3
[Fact] public async Task IndexDocument_LowTextDensityPdfPage_FallsBackToVisionLlmParser();
[Fact] public async Task UploadDocument_Exceeding25MbOrDisallowedMime_ReturnsValidationError();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter ChunkerAndParserTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter DocumentIngestionTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `DocumentRag` schema (`HNSW` + `GIN` index), MinIO storage, `CompositeDocumentParser` (`PdfPig` + `OpenXml` + Vision LLM fallback), `StructureAwareChunker`, `IndexDocumentJob` và Endpoints**

- [ ] **Step 4: Chạy tests xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter ChunkerAndParserTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter DocumentIngestionTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/DocumentRag src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests
git commit -m "feat(rag): add document vault, versioning, composite parser and Hangfire indexing"
```

---

### Task 7: Hybrid RRF Search (pgvector + Vietnamese FTS), Lọc ACL Trước Xếp Hạng & Ẩn Trích Dẫn Lịch Sử

**Files:**
- Create: `src/backend/Modules/DocumentRag/Services/HybridRagSearchService.cs`
- Create: `src/backend/Modules/DocumentRag/Services/ContractMetadataExtractor.cs`
- Create: `src/backend/Modules/DocumentRag/Services/CitationRedactionService.cs`
- Create: `src/backend/Modules/DocumentRag/Domain/DocumentAclPolicy.cs`
- Test: `tests/SmeAssistant.IntegrationTests/DocumentRag/HybridRagAndAclTests.cs`

**Interfaces:**
- Consumes: `DocumentRagDbContext`, `document_chunks`, `ITenantContext` (Task 6).
- Produces:
  - `IHybridRagSearchService`: `Task<IReadOnlyList<RagChunkHit>> SearchAsync(string query, int topK = 6, double minScore = 0.25, CancellationToken ct)` — chạy song song `pgvector` cosine top 20 + `ts_rank_cd` (`unaccent`) top 20, pre-filter cứng `tenant_id`, `deleted_at IS NULL`, `is_latest = true`, `status = 'Ready'`, `access_level = ANY(@allowedLevels)`, trộn bằng RRF.
  - `ICitationRedactionService`: `Task<IReadOnlyList<CitationDto>> RedactStaleCitationsAsync(IReadOnlyList<CitationDto> storedCitations, WorkspaceRole viewerRole, CancellationToken ct)` — thay nội dung/link bằng `[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]` nếu không còn quyền.
  - `IContractMetadataExtractor`: trích xuất gợi ý `contract_no`, `counterparty_name`, `start_date`, `end_date`, `contract_value` từ tài liệu `Contract`.

- [ ] **Step 1: Viết integration tests cho Hybrid RRF, pre-filter ACL và Review Focus #4 (siết quyền/xóa tài liệu che trích dẫn cũ)**

```csharp
[Fact] public async Task HybridSearch_MatchesExactVietnameseContractCodeAndSemanticMeaningViaRrf();
[Fact] public async Task HybridSearch_AsSalesStaff_NeverReturnsFinanceOrExecutiveConfidentialChunks();
[Fact] public async Task HybridSearch_ExcludesSupersededVersionChunksAndSoftDeletedDocs();
[Fact] public async Task RedactCitations_WhenDocTightenedToConfidentialOrDeleted_MasksExcerptAndLink(); // Review Focus #4
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter HybridRagAndAclTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `DocumentAclPolicy`, `HybridRagSearchService` (Dapper SQL RRF + `unaccent`), `CitationRedactionService` và `ContractMetadataExtractor`**

- [ ] **Step 4: Chạy test xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter HybridRagAndAclTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/DocumentRag tests/SmeAssistant.IntegrationTests
git commit -m "feat(rag): add pre-filtered Hybrid RRF search and live citation ACL redaction"
```

---

### Task 8: Giao Diện Frontend Giai Đoạn 2 — Kho Tài Liệu & Khung Xem Trích Dẫn PDF

**Files:**
- Create: `src/frontend/src/features/documents/DocumentVaultPage.tsx`
- Create: `src/frontend/src/features/documents/UploadDocumentModal.tsx`
- Create: `src/frontend/src/features/documents/ContractSuggestionBanner.tsx`
- Create: `src/frontend/src/shared/components/PdfCitationDrawer.tsx`
- Modify: `src/frontend/src/app/router.tsx`
- Test: `src/frontend/src/features/documents/__tests__/DocumentVaultPage.test.tsx`

**Interfaces:**
- Consumes: Document REST endpoints (`upload`, `upload-version`, `list`, `presigned-download`, `soft-delete`, `contract-suggestion`).
- Produces: Component tái sử dụng `PdfCitationDrawer({ documentId, pageNumber, excerpt, isRedacted, onClose })` cho Phase 3 Copilot.

- [ ] **Step 1: Viết Vitest unit test cho `DocumentVaultPage` & `PdfCitationDrawer` (hiển thị trạng thái `Pending/Ready/PausedQuota/Failed` và trạng thái trích dẫn bị che)**

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `npm --prefix src/frontend test -- --run DocumentVaultPage`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `DocumentVaultPage`, `UploadDocumentModal`, `ContractSuggestionBanner` (1-click lưu sang `contracts`) và `PdfCitationDrawer` (`PDF.js`)**

- [ ] **Step 4: Chạy test & build xác nhận PASS**

Run: `npm --prefix src/frontend test -- --run DocumentVaultPage`
Run: `npm --prefix src/frontend run build`
Expected: PASS & build sạch.

- [ ] **Step 5: Commit**

```bash
git add src/frontend
git commit -m "feat(phase2-ui): add Document Vault UI and PDF citation drawer"
```

---

## Phase 3: AI Agent, Text-to-SQL 6 Lớp & Biểu Đồ

### Task 9: Analytical Views PostgreSQL (`03_analytical_views.sql`), Static SQL Guardrail & Safe Text-to-SQL Executor

**Files:**
- Create: `database/scripts/03_analytical_views.sql`
- Create: `src/backend/Modules/AiAgent/AiAgent.csproj`
- Create: `src/backend/Modules/AiAgent/Domain/AiQueryLog.cs`
- Create: `src/backend/Modules/AiAgent/Sql/SemanticViewRegistry.cs`
- Create: `src/backend/Modules/AiAgent/Sql/StaticSqlGuardrail.cs`
- Create: `src/backend/Modules/AiAgent/Sql/SafeTextToSqlExecutor.cs`
- Test: `tests/SmeAssistant.UnitTests/AiAgent/StaticSqlGuardrailTests.cs`
- Test: `tests/SmeAssistant.IntegrationTests/AiAgent/TextToSqlSecurityTests.cs`

**Interfaces:**
- Consumes: `analytics_view_owner`, `ai_connector`, `ai_ro_{4 roles}`, `FORCE RLS` trên các bảng `ErpCore` (Tasks 1–4).
- Produces:
  - 10 Views (`security_invoker = false`, `security_barrier = true`, owned by `analytics_view_owner`): `vw_revenue_daily`, `vw_profit_margin`, `vw_inventory_health`, `vw_stock_movements`, `vw_product_velocity`, `vw_ar_aging`, `vw_contracts_status`, `vw_sales_by_rep`, `vw_my_sales_orders`, `vw_product_catalog_stock` + `GRANT SELECT` đúng theo 4 `ai_ro_*` roles.
  - `ISemanticViewRegistry`: trả về DDL + từ điển nghiệp vụ tiếng Việt và allowlist View theo `WorkspaceRole`.
  - `IStaticSqlGuardrail`: `GuardrailResult Validate(string sql, IReadOnlySet<string> allowedViews)`.
  - `ISafeTextToSqlExecutor`: `Task<SqlExecutionResult> ExecuteAsync(string sql, CancellationToken ct)` — chạy `BEGIN TRANSACTION READ ONLY; SET LOCAL statement_timeout = '5000ms'; SET LOCAL ROLE ai_ro_<role>; SET LOCAL app.current_tenant_id = ...; SET LOCAL app.current_user_id = ...;` + bọc `LIMIT 200` + ghi `ai_query_logs`.

- [ ] **Step 1: Viết unit tests cho `StaticSqlGuardrail` và integration tests PostgreSQL thực cho 6 lớp bảo mật + Review Focus #1 (vượt rào CTE/comment/bảng gốc)**

```csharp
[Theory]
[InlineData("DELETE FROM sales_orders")]
[InlineData("SELECT * FROM vw_revenue_daily; DROP TABLE users")]
[InlineData("WITH x AS (SELECT * FROM users) SELECT * FROM x -- bypass")] // Review Focus #1
[InlineData("SELECT * FROM pg_catalog.pg_roles")]
public void Guardrail_RejectsUnsafeOrDisallowedSql(string sql);

[Fact] public async Task PostgresEngine_AiRoSales_DeniedDirectAccessToBaseTablesAndProfitView(); // Review Focus #1
[Fact] public async Task PostgresEngine_AiRoOwner_IsolatedStrictlyToCurrentTenantViaForceRls();
[Fact] public async Task PostgresEngine_AiRoSales_VwMySalesOrders_ReturnsOnlyOwnOrders();
[Fact] public async Task SafeExecutor_EnforcesLimit200And5000msTimeoutAndLogsToAiQueryLogs();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter StaticSqlGuardrailTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter TextToSqlSecurityTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `03_analytical_views.sql`, `SemanticViewRegistry`, `StaticSqlGuardrail` và `SafeTextToSqlExecutor` (Dapper trên connection pool `ai_connector`)**

- [ ] **Step 4: Chạy tests xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter StaticSqlGuardrailTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter TextToSqlSecurityTests`
Expected: PASS (mọi ca vượt rào đều bị chặn cả ở Lớp 2 và Lớp 3/4 PostgreSQL).

- [ ] **Step 5: Commit**

```bash
git add database/scripts/03_analytical_views.sql src/backend/Modules/AiAgent tests
git commit -m "feat(ai-sql): add 6-layer safe Text-to-SQL with security_barrier views and 4 RO DB roles"
```

---

### Task 10: Semantic Kernel Orchestrator, 5 Plugins, Streaming SSE & Chat History

**Files:**
- Create: `src/backend/Modules/AiAgent/Domain/ChatSession.cs`
- Create: `src/backend/Modules/AiAgent/Domain/ChatMessage.cs`
- Create: `src/backend/Modules/AiAgent/Persistence/AiAgentDbContext.cs`
- Create: `src/backend/Modules/AiAgent/Plugins/SearchInternalDocumentsPlugin.cs`
- Create: `src/backend/Modules/AiAgent/Plugins/QueryBusinessMetricsPlugin.cs`
- Create: `src/backend/Modules/AiAgent/Plugins/BuildChartSpecPlugin.cs`
- Create: `src/backend/Modules/AiAgent/Plugins/GetActiveAnomaliesPlugin.cs`
- Create: `src/backend/Modules/AiAgent/Plugins/CreateActionProposalPlugin.cs`
- Create: `src/backend/Modules/AiAgent/Orchestration/AgentOrchestrator.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/CopilotChatEndpoints.cs`
- Modify: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.UnitTests/AiAgent/AgentOrchestratorTests.cs`
- Test: `tests/SmeAssistant.IntegrationTests/AiAgent/CopilotSseEndpointTests.cs`

**Interfaces:**
- Consumes: `IHybridRagSearchService`, `ICitationRedactionService` (Task 7), `ISafeTextToSqlExecutor` (Task 9), `IAnomalyQueryService` & `IApprovalQueueService` interfaces (implemented in Tasks 12–13), `IQuotaService`.
- Produces:
  - `IAgentOrchestrator`: `IAsyncEnumerable<AgentStreamEvent> StreamReplyAsync(Guid sessionId, string userPrompt, CancellationToken ct)` — giới hạn max `5` tool calls, tự sửa SQL tối đa `1` lần, bọc kết quả RAG trong `<internal_document_context>...</internal_document_context>`, phát 6 loại sự kiện SSE (`status`, `token`, `citations`, `table_and_sql`, `chart`, `proposal`).
  - `POST /api/v1/copilot/sessions/{id}/messages/stream` (SSE) & `GET /api/v1/copilot/sessions/{id}/messages` (áp dụng live `CitationRedactionService`).

- [ ] **Step 1: Viết unit & integration tests cho Orchestrator (max 5 tool loops, 1 SQL self-correction retry, no-hallucination fallback, chart JSON validation, SSE stream events)**

```csharp
[Fact] public async Task Orchestrator_StopsAtMax5ToolIterations_AndWrapsRagOutputInDelimiters();
[Fact] public async Task QueryMetricsPlugin_OnPostgresSyntaxError_RetriesExactlyOnce();
[Fact] public async Task SearchDocumentsPlugin_WhenZeroHits_ReturnsNoInfoDirectiveToPreventHallucination();
[Fact] public async Task BuildChartSpecPlugin_ValidatesAllowedChartTypesAndSeriesSchema();
[Fact] public async Task GetChatHistory_AppliesLiveCitationRedactionBeforeReturningMessages();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter AgentOrchestratorTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter CopilotSseEndpointTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `AiAgentDbContext`, 5 Plugins, `AgentOrchestrator` (mockable `IChatClient` cho test), SSE endpoint và RLS policies**

- [ ] **Step 4: Chạy tests xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.UnitTests --filter AgentOrchestratorTests`
Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter CopilotSseEndpointTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/AiAgent src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests
git commit -m "feat(ai-agent): add Semantic Kernel orchestrator, 5 plugins and SSE streaming chat"
```

---

### Task 11: Giao Diện Frontend Giai Đoạn 3 — Trợ Lý AI Copilot, Biểu Đồ ECharts & Kiểm Chứng SQL

**Files:**
- Create: `src/frontend/src/shared/hooks/useCopilotStream.ts`
- Create: `src/frontend/src/shared/components/DynamicChartCard.tsx`
- Create: `src/frontend/src/features/copilot/CopilotPage.tsx`
- Create: `src/frontend/src/features/copilot/SqlVerificationPanel.tsx`
- Create: `src/frontend/src/features/copilot/ProposalPreviewCard.tsx`
- Modify: `src/frontend/src/app/router.tsx`
- Test: `src/frontend/src/features/copilot/__tests__/CopilotPage.test.tsx`

**Interfaces:**
- Consumes: SSE stream endpoint (Task 10), `PdfCitationDrawer` (Task 8).
- Produces: Màn hình trung tâm `CopilotPage` (3 cột: Lịch sử phiên | Chat + ECharts + Thẻ đề xuất | Ngăn kéo Nguồn PDF & Kiểm chứng SQL).

- [ ] **Step 1: Viết Vitest tests cho `useCopilotStream`, `DynamicChartCard` (render đủ 6 loại chart / fallback an toàn khi spec lỗi) và `CopilotPage` (bấm trích dẫn `[1]` mở đúng trang PDF)**

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `npm --prefix src/frontend test -- --run CopilotPage`
Expected: FAIL.

- [ ] **Step 3: Cài đặt SSE hook, ECharts wrapper (`DynamicChartCard`), `SqlVerificationPanel`, `ProposalPreviewCard` và `CopilotPage`**

- [ ] **Step 4: Chạy test & build xác nhận PASS**

Run: `npm --prefix src/frontend test -- --run CopilotPage`
Run: `npm --prefix src/frontend run build`
Expected: PASS & build sạch.

- [ ] **Step 5: Commit**

```bash
git add src/frontend
git commit -m "feat(phase3-ui): add AI Copilot SSE chat, dynamic ECharts and SQL/PDF verification panel"
```

---

## Phase 4: Cảnh Báo Bất Thường & Phê Duyệt (Human-in-the-Loop)

### Task 12: Module `AnomalyAutomation` — Hàng Đợi Phê Duyệt, 4 `IActionHandler` Idempotent, Email Nền Tảng & Audit Log Bất Biến

**Files:**
- Create: `src/backend/Modules/AnomalyAutomation/AnomalyAutomation.csproj`
- Create: `src/backend/Modules/AnomalyAutomation/Domain/ActionProposal.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Domain/AuditLog.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Persistence/AnomalyAutomationDbContext.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Abstractions/IActionHandler.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Abstractions/IEmailSender.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Services/ApprovalQueueService.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Services/AuditLogWriter.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Services/PlatformSmtpEmailSender.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Handlers/CreatePurchaseRequestHandler.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Handlers/SendDebtReminderEmailHandler.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Handlers/SendContractRenewalEmailHandler.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Handlers/GenerateAndSendReportHandler.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Jobs/ExecuteProposalJob.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/ApprovalEndpoints.cs`
- Modify: `database/scripts/02_rls_policies.sql`
- Test: `tests/SmeAssistant.IntegrationTests/AnomalyAutomation/ApprovalQueueAndIdempotencyTests.cs`

**Interfaces:**
- Consumes: `IProcurementService` (Task 4), `ErpDbContext`, `ITenantContext`, Hangfire, `ClosedXML`/`QuestPDF`.
- Produces:
  - `IApprovalQueueService`: `CreateProposalAsync`, `ApproveAsync(Guid proposalId, JsonDocument? editedPayload)`, `RejectAsync(Guid proposalId, string reason)`, `ExpireStaleProposalsAsync` (`> 7 ngày`).
  - `IAuditWriter`: append-only `WriteAsync(AuditEntry)` (cấm `UPDATE`/`DELETE` qua DB trigger hoặc privilege trên `audit_logs`).
  - `IEmailSender`: gửi qua SMTP/Resend chung nền tảng với `From: "{TenantName} (qua SME Assistant)"` và `Reply-To: tenants.reply_to_email`.

- [ ] **Step 1: Viết integration tests cho phân quyền duyệt, chuyển tiếp vượt hạn mức, Audit Log bất biến và Review Focus #5 (bấm duyệt song song / retry không gửi trùng email)**

```csharp
[Fact] public async Task CreatePurchaseRequest_BelowWarehouseQtyLimit_AllowsWarehouseManagerWithoutCostPrice();
[Fact] public async Task CreatePurchaseRequest_AboveWarehouseQtyLimit_RoutesToOwnerAndBlocksWarehouseManager();
[Fact] public async Task SendContractRenewalEmail_AllowsOwnerOnly_RejectsAccountant();
[Fact] public async Task SendDebtReminderEmail_SetsTenantDisplayNameAndReplyToHeader();
[Fact] public async Task ConcurrentApproveAndHangfireRetry_ExecutesEmailSenderExactlyOnce(); // Review Focus #5
[Fact] public async Task AuditLogs_PreventsUpdateOrDeleteAndRecordsApprovalTrail();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ApprovalQueueAndIdempotencyTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `ApprovalQueueService` (atomic `UPDATE ... WHERE status = 'PendingApproval'`), 4 `IActionHandler`s với `execution_idempotency_key`, `PlatformSmtpEmailSender`, `AuditLogWriter` (kèm DB rule/trigger chống UPDATE/DELETE trên `audit_logs`) và Endpoints**

- [ ] **Step 4: Chạy test xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ApprovalQueueAndIdempotencyTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/AnomalyAutomation src/backend/SmeAssistant.Api database/scripts/02_rls_policies.sql tests
git commit -m "feat(approvals): add HITL approval queue, 4 idempotent action handlers and immutable audit logs"
```

---

### Task 13: 5 Bộ Quét Bất Thường Tất Định, SignalR Hub & Giao Diện Frontend Giai Đoạn 4

**Files:**
- Create: `src/backend/Modules/AnomalyAutomation/Domain/Anomaly.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Domain/TenantAlertRule.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Scanners/RevenueDropScanner.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Scanners/LowStockAndBurnRateScanner.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Scanners/DeadStockScanner.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Scanners/ExpiringContractScanner.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Scanners/OverdueInvoiceScanner.cs`
- Create: `src/backend/Modules/AnomalyAutomation/Jobs/RunTenantAnomalyScansJob.cs`
- Create: `src/backend/SmeAssistant.Api/Hubs/AlertsHub.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/AnomalyEndpoints.cs`
- Create: `src/frontend/src/features/dashboard/DashboardPage.tsx`
- Create: `src/frontend/src/features/alerts/AlertsPage.tsx`
- Create: `src/frontend/src/features/approvals/ApprovalsInboxPage.tsx`
- Modify: `src/frontend/src/app/router.tsx`
- Test: `tests/SmeAssistant.IntegrationTests/AnomalyAutomation/AnomalyScannersTests.cs`

**Interfaces:**
- Consumes: `ErpDbContext`, `IApprovalQueueService` (Task 12), Hangfire, Redis SignalR backplane.
- Produces:
  - 5 scanners tất định (SQL + C# templates, 0 LLM calls) kèm `dedup_key`, `Snooze(7 days)`, tự sinh `ActionProposal` mẫu tương ứng và đẩy thông báo realtime qua `AlertsHub` (group theo `tenant:{tenant_id}:role:{role}`).
  - Frontend: `DashboardPage` (KPIs + Cảnh báo nóng + Hộp duyệt), `AlertsPage` (lọc/snooze/cấu hình ngưỡng), `ApprovalsInboxPage` (xem trước, chỉnh sửa payload, nút tùy chọn *"Nhờ AI viết lại câu chữ"* khi còn quota, và nút Duyệt/Từ chối).

- [ ] **Step 1: Viết integration tests cho cả 5 bộ quét, chống trùng lặp `dedup_key`, snooze 7 ngày và chạy độc lập không cần LLM**

```csharp
[Fact] public async Task RevenueDropScanner_TriggersOn30PercentDropWith14DayBaseline_AndDeduplicates();
[Fact] public async Task LowStockScanner_TriggersOnReorderOrBurnRate_AndDraftsPurchaseRequestProposal();
[Fact] public async Task DeadStockScanner_FlagsStockWithNoSalesIn60Days();
[Fact] public async Task ExpiringContractAndOverdueInvoiceScanners_DraftTypedReminderProposalsWithoutLlm();
[Fact] public async Task SnoozedAnomaly_IsSuppressedFor7Days();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter AnomalyScannersTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt 5 Scanners, `RunTenantAnomalyScansJob` (tôn trọng `tenants.timezone`), `AlertsHub`, Endpoints và 3 trang Frontend Giai đoạn 4**

- [ ] **Step 4: Chạy backend tests và build Frontend**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter AnomalyScannersTests`
Run: `npm --prefix src/frontend run build`
Expected: PASS & build sạch.

- [ ] **Step 5: Commit**

```bash
git add src/backend/Modules/AnomalyAutomation src/backend/SmeAssistant.Api src/frontend tests
git commit -m "feat(phase4): add 5 deterministic anomaly scanners, SignalR alerts and Phase 4 UI"
```

---

## Phase 5: Cứng Hóa Production & Đánh Giá AI

### Task 14: Cổng REST API Đồng Bộ Ngoài (`/api/v1/sync/*`) & Quản Lý `api_sync_keys`

**Files:**
- Create: `src/backend/Modules/IdentityTenancy/Domain/ApiSyncKey.cs`
- Create: `src/backend/Modules/IdentityTenancy/Services/ApiSyncKeyService.cs`
- Create: `src/backend/SmeAssistant.Api/Authentication/ApiKeyAuthenticationHandler.cs`
- Create: `src/backend/Modules/ErpCore/Services/ExternalSyncService.cs`
- Create: `src/backend/SmeAssistant.Api/Endpoints/ExternalSyncEndpoints.cs`
- Create: `src/frontend/src/features/settings/ApiKeysAndAuditPage.tsx`
- Test: `tests/SmeAssistant.IntegrationTests/ErpCore/ExternalSyncApiTests.cs`

**Interfaces:**
- Consumes: `ErpDbContext`, `IdentityDbContext`, `IAuditWriter` (Tasks 2, 4, 12).
- Produces:
  - Endpoints: `POST /api/v1/sync/products`, `/inventory`, `/orders`, `/invoices` xác thực qua `X-API-Key` (băm SHA-256 so với `api_sync_keys.key_hash`, gắn cứng `ITenantContext.TenantId` và `scopes`).
  - Idempotent upsert theo `external_ref_id`, đặt `origin = ExternalSync`, bỏ qua trừ tồn kho tự động.

- [ ] **Step 1: Viết integration tests cho xác thực `X-API-Key`, scope, thu hồi key và Review Focus #2 (replay batch đồng bộ không nhân đôi/không trừ tồn kho)**

```csharp
[Fact] public async Task SyncOrders_WithValidApiKey_UpsertsIdempotentlyAndDoesNotDeductInventory(); // Review Focus #2
[Fact] public async Task SyncEndpoint_WithRevokedOrWrongScopeApiKey_Returns401Or403();
[Fact] public async Task SyncInventory_UpdatesBalancesWithinKeyTenantOnly();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ExternalSyncApiTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `ApiSyncKeyService`, `ApiKeyAuthenticationHandler`, `ExternalSyncService`, Endpoints và màn hình quản lý API Key & Audit Log trên Frontend**

- [ ] **Step 4: Chạy test & build xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter ExternalSyncApiTests`
Run: `npm --prefix src/frontend run build`
Expected: PASS & build sạch.

- [ ] **Step 5: Commit**

```bash
git add src/backend src/frontend tests
git commit -m "feat(sync): add idempotent external sync API with scoped X-API-Key authentication"
```

---

### Task 15: Quản Lý Hạn Mức Token (80%/100% & `PausedQuota`), Redis Rate Limiting, Observability & Seed Data

**Files:**
- Create: `src/backend/Modules/AiAgent/Domain/AiUsageLog.cs`
- Create: `src/backend/Modules/AiAgent/Services/TokenQuotaService.cs`
- Create: `src/backend/SmeAssistant.Api/Configuration/RateLimitingExtensions.cs`
- Create: `src/backend/SmeAssistant.Api/Configuration/ObservabilityExtensions.cs`
- Create: `database/seed/seed_demo_tenants.sql`
- Modify: `src/backend/Modules/DocumentRag/Jobs/IndexDocumentJob.cs`
- Modify: `src/backend/Modules/AiAgent/Orchestration/AgentOrchestrator.cs`
- Modify: `src/backend/Modules/IdentityTenancy/Services/PlatformAdminService.cs`
- Test: `tests/SmeAssistant.IntegrationTests/AiAgent/TokenQuotaAndRateLimitTests.cs`

**Interfaces:**
- Consumes: `AiAgentDbContext`, `DocumentRagDbContext`, `INotificationDispatcher`, Hangfire, Redis.
- Produces:
  - `IQuotaService`: `CheckAvailableAsync(Guid tenantId)`, `RecordUsageAsync(UsageRecord)` (bắn cảnh báo ở `80%` & `100%` tới `Owner` + `PlatformAdmin`), `ResumePausedDocumentsAsync(Guid tenantId)` (tự động re-enqueue các tài liệu `PausedQuota` khi `PlatformAdmin` nâng quota).
  - Redis sliding-window rate limiter tách theo `(tenant_id, user_id)`.
  - Serilog structured JSON logs + OpenTelemetry tracing xuyên suốt HTTP -> Semantic Kernel -> PostgreSQL -> Hangfire.

- [ ] **Step 1: Viết integration tests cho Review Focus #3 (chặn mềm ở 100% quota, tài liệu chuyển `PausedQuota` và tự tiếp tục khi nâng quota; ERP & Anomaly vẫn chạy bình thường)**

```csharp
[Fact] public async Task Quota_At80Percent_EmitsWarningNotificationOncePerMonth();
[Fact] public async Task Quota_At100Percent_SoftBlocksChatAndSetsNewDocToPausedQuota_WhileErpAndScannersContinue(); // Review Focus #3
[Fact] public async Task PlatformAdmin_IncreasingQuota_ResumesPausedQuotaDocumentsAutomatically(); // Review Focus #3
[Fact] public async Task RateLimiter_ThrottlesExcessiveChatRequestsPerTenantAndUser();
```

- [ ] **Step 2: Chạy test xác nhận FAIL**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter TokenQuotaAndRateLimitTests`
Expected: FAIL.

- [ ] **Step 3: Cài đặt `TokenQuotaService`, kết nối vào `AgentOrchestrator`, `IndexDocumentJob`, `PlatformAdminService`, thêm Redis Rate Limiting, Serilog + OpenTelemetry và `database/seed/seed_demo_tenants.sql` (2 SME demo)**

- [ ] **Step 4: Chạy tests xác nhận PASS**

Run: `dotnet test tests/SmeAssistant.IntegrationTests --filter TokenQuotaAndRateLimitTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/backend database/seed tests
git commit -m "feat(ops): add 80/100% token quota guard, PausedQuota resume, rate limiting and OpenTelemetry"
```

---

### Task 16: Bộ Kiểm Thử Hồi Quy Bảo Mật Toàn Hệ Thống, AI Eval Harness Tiếng Việt & Tài Liệu Vận Hành

**Files:**
- Create: `tests/SmeAssistant.IntegrationTests/Security/EndToEndSecurityRegressionTests.cs`
- Create: `tests/SmeAssistant.AiEval/SmeAssistant.AiEval.csproj`
- Create: `tests/SmeAssistant.AiEval/Datasets/vietnamese_sme_golden_40.json`
- Create: `tests/SmeAssistant.AiEval/Program.cs`
- Create: `infra/Dockerfile.backend`
- Create: `infra/Dockerfile.frontend`
- Create: `README.md`

**Interfaces:**
- Consumes: Toàn bộ hệ thống Backend, Frontend, PostgreSQL scripts và `seed_demo_tenants.sql`.
- Produces:
  - `EndToEndSecurityRegressionTests`: xác nhận toàn bộ Anti-Goals (0 rò rỉ giữa 2 tenant trên ERP/RAG/SQL; 0 rò rỉ tài chính cho `SalesStaff` & `WarehouseManager`; 0 hành động ghi không qua Approval Queue).
  - `SmeAssistant.AiEval`: CLI chấm điểm tự động trên 40 câu hỏi tiếng Việt mẫu (15 RAG có đáp án & trích dẫn đúng, 5 RAG không có trong tài liệu kiểm tra chống bịa, 20 Text-to-SQL chia đều cho 4 vai trò).
  - `Dockerfile.backend`, `Dockerfile.frontend`, `README.md` (hướng dẫn chạy Docker Compose, biến môi trường, backup `pg_dump` + MinIO, chạy Security Suite & AI Eval).

- [ ] **Step 1: Viết `EndToEndSecurityRegressionTests` phủ toàn bộ ma trận 2 tenant × 4 vai trò × 4 phân hệ (ERP, RAG, Text-to-SQL, Approvals)**

- [ ] **Step 2: Xây dựng bộ 40 câu hỏi `vietnamese_sme_golden_40.json` và runner `SmeAssistant.AiEval` (hỗ trợ chạy offline với mock LLM cho CI và online với LLM API thật)**

- [ ] **Step 3: Viết `Dockerfile.backend`, `Dockerfile.frontend` (Nginx proxy `/api` + SSE + SignalR) và `README.md`**

- [ ] **Step 4: Chạy toàn bộ test suite & build production Docker images**

Run: `dotnet test src/backend/SmeAssistant.sln`
Run: `npm --prefix src/frontend test -- --run && npm --prefix src/frontend run build`
Run: `docker compose -f infra/docker-compose.yml config`
Expected: Toàn bộ Unit + Integration + Security Regression tests PASS; Frontend tests & build PASS; Docker Compose config hợp lệ.

- [ ] **Step 5: Commit**

```bash
git add tests infra README.md
git commit -m "test(prod): add E2E security regression suite, Vietnamese AI eval harness and production Dockerfiles"
```
