# Thiết Kế Hệ Thống: Trợ Lý Quản Trị & Tự Động Hóa Nghiệp Vụ Cho SMEs (AI Agent + RAG)

- **Ngày tạo:** 2026-12-02
- **Trạng thái:** Sẵn sàng phê duyệt (Đã qua kiểm duyệt kỹ thuật — Builder Check Passed)
- **Quy mô:** Dự án hoàn chỉnh (Full Project — Multi-tenant Production System)
- **Kiến trúc đã chọn:** Phương án 3 — Modular Monolith thuần ASP.NET Core (.NET 8 LTS + Semantic Kernel + Hangfire + PostgreSQL/pgvector + React TypeScript)

---

## 1. Mục Đích & Bối Cảnh (Intent & Why)

### Bài toán thực tế
Các doanh nghiệp vừa và nhỏ (SMEs) thường lưu trữ tài liệu nghiệp vụ quan trọng (hợp đồng kinh tế, hóa đơn đầu vào/đầu ra, quy trình vận hành chuẩn SOP, chính sách bán hàng) rải rác trong các file PDF/Word trên máy tính cá nhân hoặc thư mục dùng chung, trong khi dữ liệu giao dịch (sản phẩm, tồn kho, đơn hàng, công nợ) nằm trong cơ sở dữ liệu bán hàng hoặc file Excel rời rạc. Chủ doanh nghiệp và quản lý mất nhiều thời gian để:
- Tra cứu điều khoản hợp đồng, quy định nội bộ hoặc đối chiếu hóa đơn cũ.
- Tổng hợp báo cáo doanh thu, tồn kho, công nợ theo nhiều góc nhìn khác nhau.
- Phát hiện sớm các rủi ro vận hành (doanh thu sụt giảm bất thường, hàng sắp hết kho, hợp đồng sắp hết hạn, công nợ quá hạn) và triển khai hành động xử lý kịp thời.

### Điểm khác biệt cốt lõi
Xây dựng một **Hệ thống Quản trị SME tích hợp AI Agent** cho phép nhiều doanh nghiệp sử dụng độc lập (Multi-tenant Workspace), kết hợp 4 năng lực trong một trải nghiệm thống nhất:
1. **RAG tài liệu nội bộ chính xác có trích dẫn:** Tải file PDF/Word lên kho tài liệu phân quyền và hỏi đáp có dẫn nguồn cụ thể (tên tài liệu, số trang, đoạn trích).
2. **Text-to-SQL có kiểm soát phân quyền + Biểu đồ tự động:** Hỏi số liệu kinh doanh bằng tiếng Việt tự nhiên -> AI chuyển thành truy vấn SQL an toàn tuyệt đối ở tầng PostgreSQL -> trả về câu trả lời kèm bảng và biểu đồ trực quan.
3. **Cảnh báo bất thường tự động:** Hệ thống tự động quét định kỳ số liệu doanh thu, tồn kho, công nợ và thời hạn hợp đồng để phát hiện bất thường và thông báo kịp thời.
4. **Tự động hóa nghiệp vụ có con người phê duyệt (Human-in-the-Loop):** Hệ thống chủ động soạn sẵn hành động nghiệp vụ (phiếu đề nghị nhập hàng, email nhắc công nợ/gia hạn hợp đồng, báo cáo tổng hợp theo yêu cầu hoặc từ cảnh báo) đưa vào Hàng đợi phê duyệt; chỉ thực thi và ghi Audit Log khi người có thẩm quyền bấm **Duyệt**.

---

## 2. Mục Tiêu, Ngoài Phạm Vi & Phản Mục Tiêu

### Mục tiêu (Goals)
- **Sẵn sàng vận hành thực tế:** Kiến trúc đầy đủ từ quản trị nền tảng (`PlatformAdmin`), cô lập dữ liệu đa doanh nghiệp, lưu trữ file, xử lý bất đồng bộ, giám sát chi phí AI đến đóng gói Docker triển khai production.
- **Dữ liệu linh hoạt (Hybrid ERP):** Có sẵn các phân hệ quản trị cốt lõi khép kín (từ đơn bán hàng tự động trừ kho/tạo hóa đơn đến đề nghị nhập hàng & phiếu nhập kho) cho SME chưa có phần mềm dùng ngay, đồng thời hỗ trợ import Excel/CSV và đồng bộ qua REST API (không trừ đúp tồn kho) cho SME đã có phần mềm bán hàng/POS bên ngoài.
- **Bảo mật dữ liệu đa lớp:** Cô lập tuyệt đối giữa các doanh nghiệp (Tenant) và giữa các vai trò trong cùng doanh nghiệp (RBAC) ở cả tầng ứng dụng, tầng tìm kiếm RAG lẫn tầng thực thi SQL trong PostgreSQL.
- **Minh bạch & kiểm chứng được:** Mọi câu trả lời RAG đều có nguồn trích dẫn (có kiểm tra quyền trực tiếp khi đọc lịch sử); mọi số liệu Text-to-SQL đều có thể kiểm tra câu SQL và bảng dữ liệu gốc; mọi hành động tự động đều đi qua phê duyệt và ghi Audit Log bất biến.

### Ngoài phạm vi ở Phiên bản 1 (Non-Goals)
- Không xây dựng hệ thống kế toán thuế theo Thông tư 200/133, không phát hành hóa đơn điện tử kết nối trực tiếp Tổng cục Thuế, không làm tính lương/BHXH hay quản lý định mức sản xuất (BOM).
- Không cho phép AI Agent tự động ghi dữ liệu giao dịch hoặc gửi email ra ngoài khi chưa có người bấm duyệt.
- Không mở đăng ký công khai tự do (self-service public signup) — Workspace mới do `PlatformAdmin` cấp phát để kiểm soát chi phí LLM API.
- Không làm cấu hình SMTP riêng cho từng SME và không làm bộ đặt lịch xuất báo cáo định kỳ theo cron riêng từng SME ở v1 (dùng hạ tầng gửi mail chung của nền tảng với `Reply-To` của SME, và xuất báo cáo khi có yêu cầu trong Chat hoặc khi phát sinh Cảnh báo bất thường).
- Không xây dựng ứng dụng di động native (iOS/Android); giao diện là Web App (SPA) tương thích màn hình desktop và tablet/mobile.
- Không viết sẵn connector đặc thù cho từng phần mềm POS/ERP thương mại (KiotViet, MISA, Sapo...) ở v1; cung cấp chuẩn import Excel/CSV và API đồng bộ chuẩn hóa để cắm adapter về sau.

### Phản mục tiêu — Điều kiện thất bại (Anti-Goals)
Hệ thống bị coi là **thất bại** ngay cả khi chạy đủ tính năng nếu xảy ra bất kỳ điều nào sau đây:
- **Rò rỉ dữ liệu chéo:** Nhân viên của công ty A nhìn thấy dữ liệu/tài liệu của công ty B; hoặc Nhân viên bán hàng dùng câu hỏi khéo léo (prompt injection) để đọc lợi nhuận tổng công ty hay hợp đồng mật.
- **Sai lệch tồn kho khi chạy Hybrid:** Đơn hàng đồng bộ từ POS ngoài bị trừ tồn kho lần hai làm lệch số liệu tồn kho thật.
- **AI bịa số liệu hoặc trả lời không căn cứ:** Agent tự ước lượng doanh thu thay vì truy vấn SQL, hoặc bịa nội dung điều khoản không có trong tài liệu tải lên.
- **Ghi dữ liệu hoặc gửi email ngoài ý muốn:** Agent tự tạo phiếu nhập hàng hoặc tự gửi email cho khách hàng mà không qua xác nhận của con người.
- **Khóa chặt vào một nhà cung cấp LLM/OCR duy nhất:** Không thể đổi nhà cung cấp LLM hoặc cắm thêm OCR nội bộ mà phải viết lại nghiệp vụ.

---

## 3. Các Phương Án Kiến Trúc Đã Cân Nhắc (Approaches)

Trước khi chốt kiến trúc, đã loại bỏ **MVC render phía server** (không phù hợp cho trải nghiệm streaming AI chat, vẽ biểu đồ động và xem trích dẫn PDF song song) và ưu tiên **PostgreSQL (+ pgvector + Row-Level Security)** thay cho SQL Server vì PostgreSQL giải quyết đồng thời cô lập multi-tenant, phân quyền Text-to-SQL ở tầng engine, Hybrid RAG (Vector + Full-Text Search) trong cùng một giao dịch CSDL và không tốn chi phí bản quyền cho SME.

| Phương án | Mô tả ngắn | Ưu điểm chính | Đánh đổi |
|---|---|---|---|
| **Phương án 1:** Modular Monolith thuần Python (FastAPI + pgvector + React) | Một backend FastAPI chia module + worker ARQ/Celery. | Hệ sinh thái AI/RAG/OCR/SQLGlot phong phú nhất, 1 codebase. | Cần team thành thạo Python/FastAPI. |
| **Phương án 2:** Dual-Service Hybrid (ASP.NET Core + Python FastAPI AI Service + React) | ASP.NET Core làm ERP/Auth/Approval; Python làm AI/RAG/OCR/Anomaly. | Tận dụng ưu thế của cả .NET và Python. | Phải vận hành **2 backend, 2 ngôn ngữ, 2 pipeline deploy**, đồng bộ schema/contract phức tạp. |
| **Phương án 3 (ĐÃ CHỌN):** Modular Monolith thuần ASP.NET Core (.NET 8 LTS + Semantic Kernel + Hangfire + PostgreSQL/pgvector + React) | Toàn bộ ERP, Auth, RAG, AI Agent, Text-to-SQL, Hangfire Job nằm trong 1 solution .NET duy nhất. | Phù hợp thế mạnh ASP.NET Core; kiểu tĩnh chặt; 1 codebase dễ hoàn thiện & vận hành; Semantic Kernel + Hangfire rất ổn định. | Thư viện OCR PDF scan tiếng Việt trên .NET yếu hơn Python -> **được hóa giải** bằng cổng `IDocumentParser` (dùng `PdfPig`/`OpenXml` cho file text và fallback gọi Vision LLM API cho PDF scan/hóa đơn ảnh, có thể cắm OCR container nội bộ sau). |

**Lý do chốt Phương án 3:** Phù hợp đúng nền tảng ASP.NET Core mà chủ dự án chọn, giảm một nửa độ phức tạp vận hành so với Phương án 2, tận dụng sức mạnh bảo mật tầng engine của PostgreSQL (RLS + 4 read-only DB roles + `security_barrier` views) cho Text-to-SQL và vẫn giữ kiến trúc mở ở cổng `IDocumentParser` và `IChatClient`.

---

## 4. Ràng Buộc Kỹ Thuật & Phân Định Quyết Định

### Các quyết định đã chốt cùng chủ dự án
- **Mô hình dữ liệu:** Hybrid — ERP tích hợp sẵn có luồng khép kín (xác nhận đơn tự trừ kho & sinh hóa đơn; có Phiếu nhập kho từ đề nghị nhập hàng đã duyệt), đồng thời hỗ trợ import Excel/CSV và REST API đồng bộ ngoài (bỏ qua trừ kho tự động để tránh trừ đúp).
- **Mức độ tự động hóa AI:** Mức 2 — Đọc, phân tích, vẽ biểu đồ, cảnh báo bất thường + tự soạn hành động nghiệp vụ đưa vào Hàng đợi phê duyệt (Human-in-the-Loop).
- **Mô hình triển khai & Cấp tài khoản:** Multi-tenant bằng Workspace (`tenant_id` cô lập cứng mọi dữ liệu), cấp Workspace qua **`PlatformAdmin`** (vận hành nền tảng cấp Workspace, gói & quota; Chủ DN tự mời nhân viên vào Workspace của mình).
- **Kênh gửi Email khách hàng:** Hạ tầng gửi email chung của nền tảng (hiển thị tên SME + `Reply-To` về email SME).
- **Lập lịch báo cáo (`GenerateAndSendReport`):** Chỉ kích hoạt theo yêu cầu trong Chat AI và từ Cảnh báo bất thường ở v1.
- **Bộ vai trò RBAC:** `PlatformAdmin` (cấp nền tảng) + 4 vai trò SME trong Workspace (`Owner`, `Accountant`, `WarehouseManager`, `SalesStaff`).
- **Ngăn xếp công nghệ:** ASP.NET Core + Semantic Kernel + Hangfire + PostgreSQL (`pgvector` + RLS) + React (TypeScript).

### Các lựa chọn kỹ thuật đề xuất mặc định *(Quyết định của kiến trúc sư — chủ dự án rà soát khi duyệt)*
1. **Runtime & Stack:** `.NET 8 LTS`, `EF Core 8` (CRUD/Migrations) + `Dapper` (Hybrid RAG/Text-to-SQL), `Microsoft.Extensions.AI` + `Microsoft.SemanticKernel`, `Hangfire` (PostgreSQL storage), `MinIO/S3`, `Redis`, `React 18 + TypeScript + Vite + TailwindCSS + shadcn/ui + Apache ECharts + PDF.js`.
2. **Cơ chế bảo mật PostgreSQL cho Text-to-SQL:** Không dùng `security_invoker = true` với role không có quyền bảng gốc (vì PostgreSQL sẽ báo `permission denied`). Thay vào đó dùng **1 role sở hữu View phi-superuser (`analytics_view_owner`, không có `BYPASSRLS`)** + `security_invoker = false` + `security_barrier = true` + `FORCE ROW LEVEL SECURITY` trên bảng gốc + **4 read-only DB roles riêng theo vai trò** (`ai_ro_owner`, `ai_ro_accountant`, `ai_ro_warehouse`, `ai_ro_sales`).
3. **Giá vốn đơn hàng ở v1:** `sales_order_items.unit_cost` được chụp (snapshot) từ `products.cost_price` tại thời điểm xác nhận đơn (tính bình quân gia quyền tự động là mở rộng v2).
4. **Phân quyền duyệt & Tách loại Email:** Tách `SendReminderEmail` thành `SendDebtReminderEmail` (`Owner`/`Accountant` duyệt) và `SendContractRenewalEmail` (chỉ `Owner` duyệt). Hạn mức duyệt `CreatePurchaseRequest` của `WarehouseManager` tính theo **tổng số lượng đơn vị sản phẩm** (không lộ `cost_price`); vượt hạn mức thì chuyển thẳng 1 bước lên `Owner` duyệt.
5. **Phạm vi dữ liệu cho `SalesStaff` và `WarehouseManager`:** `customers` dùng chung trong Workspace để `SalesStaff` tạo đơn thuận tiện (chỉ `sales_orders` lọc theo `sales_rep_id`); `WarehouseManager` xem đơn hàng qua **Fulfillment DTO** đã lược bỏ toàn bộ trường tiền tệ (`unit_price`, `unit_cost`, `total_amount`, `total_cost`).
6. **Vòng đời tài liệu & Trích dẫn lịch sử:** Hỗ trợ soft-delete + versioning nhẹ (`version_group_id`, `version_number`, `is_latest`) để cập nhật SOP/hợp đồng mới mà không gãy `contracts.document_id`; khi xem lại lịch sử chat, hệ thống kiểm tra lại ACL hiện tại của tài liệu và ẩn trích dẫn nếu tài liệu đã bị xóa hoặc bị siết quyền.
7. **Độc lập cảnh báo với LLM & Xử lý hết quota token:** Toàn bộ bộ quét bất thường và bản nháp đề xuất mặc định chạy bằng **SQL + template C# tất định** (không tốn token và vẫn chạy khi hết quota/LLM gián đoạn). Khi đạt 100% `monthly_token_quota`, hệ thống chỉ chặn mềm Chat AI, Vision OCR và tạm dừng Embedding (`PausedQuota`), còn nghiệp vụ ERP & cảnh báo vẫn hoạt động bình thường.

---

## 5. Kiến Trúc Tổng Thể Hệ Thống (High-Level Architecture)

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                    FRONTEND — React + TypeScript (SPA)                      │
│  [AI Copilot Chat (SSE) + Dynamic Charts + PDF Citation Viewer]             │
│  [Owner Dashboard] [ERP & Import] [Document Vault] [Alerts] [Approval Queue]│
│  [Platform Admin Portal (/admin) — Workspace & Quota Provisioning]          │
└──────────────────────────────┬──────────────────────────┬───────────────────┘
                               │ HTTPS / REST + SSE       │ WebSocket (SignalR)
                               ▼                          ▼
┌─────────────────────────────────────────────────────────────────────────────┐
│            BACKEND — ASP.NET Core 8 Modular Monolith (Single Deploy)        │
│  [Auth JWT + Tenant Middleware + Rate Limiter + Global Exception Handler]   │
│                                                                             │
│  ┌──────────────────┐ ┌──────────────────┐ ┌──────────────────────────────┐ │
│  │ IdentityTenancy  │ │     ErpCore      │ │         DocumentRag          │ │
│  │ - PlatformAdmin  │ │ - Products/Stock │ │ - Upload, Version & ACL      │ │
│  │ - Workspaces     │ │ - Orders/Invoice │ │ - IDocumentParser            │ │
│  │ - Invites & 4RBAC│ │ - PR & GoodsRec. │ │ - Chunking & Embedding       │ │
│  │ - API Sync Keys  │ │ - Contracts/Sync │ │ - Hybrid RRF Search (pgvec)  │ │
│  └──────────────────┘ └──────────────────┘ └──────────────────────────────┘ │
│  ┌───────────────────────────────────────┐ ┌──────────────────────────────┐ │
│  │               AiAgent                 │ │      AnomalyAutomation       │ │
│  │ - Semantic Kernel Orchestrator        │ │ - Hangfire Anomaly Scanners  │ │
│  │ - Plugins: RAG, Text2SQL, Chart,      │ │   (Deterministic SQL + C#)   │ │
│  │   Anomalies, ProposeAction            │ │ - Alert Rules & Dedup        │ │
│  │ - Safe SQL Validator + 4 RO DB Roles  │ │ - Approval Queue (HITL)      │ │
│  │ - Token Usage & Quota Guard           │ │ - IActionHandler Executors   │ │
│  └───────────────────────────────────────┘ │ - Shared Email/In-App + Audit│ │
│                                            └──────────────────────────────┘ │
│  ┌────────────────────────────────────────────────────────────────────────┐ │
│  │              Hangfire Background Worker (In-Process / Scalable)        │ │
│  │  [PDF/Word Indexing] [Anomaly Cron Jobs] [Post-Approval Execution]     │ │
│  └────────────────────────────────────────────────────────────────────────┘ │
└───────┬──────────────────────────┬──────────────────────┬───────────────────┘
        │                          │                      │
        ▼                          ▼                      ▼
┌──────────────────────┐  ┌─────────────────┐   ┌─────────────────────────────┐
│  PostgreSQL 16+      │  │ MinIO / S3      │   │ External Providers          │
│  - pgvector          │  │ - Raw PDF/DOCX  │   │ - LLM API (Chat/Tools/Vision│
│  - pg_trgm, unaccent │  │ - Import CSVs   │   │ - Embedding API             │
│  - FORCE RLS         │  │ - Exported PDFs │   │ - Platform SMTP / Resend    │
│  - DB Roles:         │  │   (prefixed by  │   │   (Shared Sender + Reply-To)│
│    * app_rw_role     │  │    tenant_id/)  │   └─────────────────────────────┘
│    * analytics_view_ │  └─────────────────┘
│      owner           │  ┌─────────────────┐
│    * ai_ro_{4 roles} │  │ Redis           │
│  - Hangfire Schema   │  │ - Rate Limit    │
└──────────────────────┘  │ - SignalR/Cache │
                          └─────────────────┘
```

---

## 6. Thiết Kế Chi Tiết Các Phân Hệ Cốt Lõi

### 6.1. Multi-Tenancy, Onboarding & Phân Quyền RBAC

#### Cấp phát Workspace & Quản trị nền tảng (`PlatformAdmin`)
- Hệ thống tách biệt rõ vai trò cấp nền tảng (`users.system_role = 'PlatformAdmin'`) với 4 vai trò trong Workspace (`tenant_memberships.role`).
- **Luồng cấp Workspace mới:** `PlatformAdmin` đăng nhập cổng `/admin` -> tạo Workspace mới (tên công ty, `slug`, `timezone`, `reply_to_email`, `plan`, `monthly_token_quota`, email `Owner` đầu tiên) -> hệ thống tự khởi tạo kho mặc định (`warehouses`), bộ quy tắc cảnh báo mặc định (`tenant_alert_rules`), và gửi email mời kích hoạt/đặt mật khẩu cho `Owner`.
- **Quản lý thành viên trong Workspace:** `Owner` tự mời nhân viên qua email (`tenant_invitations` với token có hiệu lực 72 giờ) và gán 1 trong 4 vai trò. Nếu 1 tài khoản thuộc nhiều Workspace (ví dụ kế toán dịch vụ làm cho nhiều SME), người dùng chuyển Workspace qua `POST /api/v1/auth/switch-tenant` để nhận JWT mới mang `tid` và `role` tương ứng.
- `PlatformAdmin` đồng thời quản lý trạng thái hoạt động Workspace (`Active`/`Suspended`), điều chỉnh hạn mức token, theo dõi chi phí AI toàn hệ thống và truy cập Hangfire Dashboard.

#### Cô lập đa doanh nghiệp (Defense-in-Depth)
Mọi bảng dữ liệu nghiệp vụ, tài liệu, chunk vector, hội thoại AI, cảnh báo và nhật ký đều bắt buộc có cột `tenant_id UUID NOT NULL`:
1. **Tầng ứng dụng:** Access Token (JWT) chứa `sub` (UserId), `tid` (TenantId), `role`, `sys_role`. `TenantMiddleware` trích xuất `ITenantContext` (tuyệt đối không nhận `tenant_id` từ client body/query). EF Core áp dụng **Global Query Filter** theo `tenant_id`.
2. **Tầng cơ sở dữ liệu (PostgreSQL `FORCE ROW LEVEL SECURITY`):** Mỗi kết nối DB (qua EF Core Interceptor hoặc Dapper Connection Factory) luôn chạy trong transaction:
   ```sql
   SELECT set_config('app.current_tenant_id', @tenantId, true);
   SELECT set_config('app.current_user_id', @userId, true);
   SELECT set_config('app.current_role', @role, true);
   ```
   Mọi bảng tenant-scoped đều bật `ENABLE ROW LEVEL SECURITY` và `FORCE ROW LEVEL SECURITY` với policy `tenant_id = current_setting('app.current_tenant_id')::uuid`.

#### Ma trận phân quyền 4 vai trò trong Workspace

| Năng lực / Phạm vi dữ liệu | Chủ DN (`Owner`) | Kế toán (`Accountant`) | Quản lý kho (`WarehouseManager`) | NV Bán hàng (`SalesStaff`) |
|---|:---:|:---:|:---:|:---:|
| Quản lý thành viên, cài đặt Workspace & ngưỡng cảnh báo | Toàn quyền | Không | Không | Không |
| Sản phẩm & danh mục | Toàn quyền | Chỉ xem | Toàn quyền *(ẩn `cost_price`)* | Chỉ xem *(ẩn `cost_price`)* |
| Tồn kho, Nhập/Xuất & Phiếu nhập kho (Goods Receipt) | Toàn quyền | Chỉ xem | Toàn quyền | Chỉ xem số tồn khả dụng |
| Khách hàng (`customers`) | Toàn quyền | Chỉ xem | Chỉ xem thông tin giao hàng | Xem & tạo khách hàng chung Workspace |
| Đơn bán hàng (`sales_orders`) | Toàn quyền | Xem tất cả | Xem **Fulfillment DTO** *(ẩn mọi trường tiền)* | Tạo & xem đơn của chính mình (`sales_rep_id`) |
| Hóa đơn, công nợ, giá vốn, lợi nhuận | Toàn quyền | Toàn quyền | **Cấm hoàn toàn** | **Cấm hoàn toàn** |
| Import Excel / API Sync | Toàn quyền | Hóa đơn/Đơn hàng | Sản phẩm/Tồn kho | Không |
| Tài liệu RAG được phép hỏi (ACL) | Tất cả 5 mức | `PublicInternal`, `Finance` | `PublicInternal`, `Warehouse` | `PublicInternal`, `Sales` |
| DB Role Text-to-SQL (`SET LOCAL ROLE`) | `ai_ro_owner` | `ai_ro_accountant` | `ai_ro_warehouse` | `ai_ro_sales` |
| Duyệt `CreatePurchaseRequest` | Duyệt mọi phiếu *(thấy giá vốn)* | Không | Duyệt dưới hạn mức **số lượng** *(vượt -> chuyển `Owner`)* | Không |
| Duyệt `SendDebtReminderEmail` | Duyệt | Duyệt | Không | Không |
| Duyệt `SendContractRenewalEmail` | Duyệt | Không | Không | Không |
| Duyệt `GenerateAndSendReport` | Duyệt | Duyệt báo cáo TC | Không | Không |

*(5 mức phân loại tài liệu ACL: `PublicInternal`, `Sales`, `Warehouse`, `Finance`, `ExecutiveConfidential`.)*

---

### 6.2. Phân Hệ Nghiệp Vụ Lõi (Hybrid ERP Core + Import/Sync)

#### Lược đồ cơ sở dữ liệu chuẩn hóa (Các bảng chính)
Mọi bảng tenant-scoped đều có `id (UUID)`, `tenant_id (UUID)`, `created_at`, `updated_at`:

- **Identity & Tenancy:**
  - `tenants` (`id`, `name`, `slug`, `plan`, `timezone`, `currency_code`, `reply_to_email`, `monthly_token_quota`, `settings_json` — gồm `warehouse_pr_max_qty_limit`, `is_active`)
  - `users` (`id`, `email`, `password_hash`, `full_name`, `system_role [PlatformAdmin|User]`, `is_active`)
  - `tenant_memberships` (`id`, `tenant_id`, `user_id`, `role`, `status`)
  - `tenant_invitations` (`id`, `tenant_id`, `email`, `role`, `token_hash`, `expires_at`, `accepted_at`, `invited_by`)
  - `api_sync_keys` (`id`, `tenant_id`, `name`, `key_hash`, `scopes`, `expires_at`, `revoked_at`)
- **ERP Core:**
  - `warehouses` (`id`, `tenant_id`, `code`, `name`, `address`, `is_default`)
  - `products` (`id`, `tenant_id`, `sku`, `name`, `category`, `unit`, `cost_price`, `sale_price`, `reorder_point`, `lead_time_days`, `is_active`, `external_ref_id`)
  - `inventory_balances` (`id`, `tenant_id`, `warehouse_id`, `product_id`, `qty_on_hand`, `qty_reserved`, `updated_at`)
  - `inventory_transactions` (`id`, `tenant_id`, `warehouse_id`, `product_id`, `txn_type [IN|OUT|ADJUST]`, `qty_delta`, `unit_cost`, `ref_type [SalesOrder|GoodsReceipt|ManualAdjust|ExternalSync]`, `ref_id`, `occurred_at`, `created_by`)
  - `customers` (`id`, `tenant_id`, `code`, `name`, `email`, `phone`, `shipping_address`, `segment`, `external_ref_id`)
  - `suppliers` (`id`, `tenant_id`, `code`, `name`, `email`, `phone`, `payment_terms_days`, `external_ref_id`)
  - `sales_orders` (`id`, `tenant_id`, `order_no`, `customer_id`, `sales_rep_id`, `warehouse_id`, `order_date`, `origin [BuiltInErp|ExternalSync]`, `status [Draft|Confirmed|Completed|Cancelled]`, `subtotal`, `discount_amount`, `tax_amount`, `total_amount`, `total_cost`, `external_ref_id`)
  - `sales_order_items` (`id`, `tenant_id`, `sales_order_id`, `product_id`, `qty`, `unit_price`, `unit_cost`, `line_total`)
  - `invoices` (`id`, `tenant_id`, `invoice_no`, `sales_order_id`, `customer_id`, `issue_date`, `due_date`, `total_amount`, `paid_amount`, `status [Unpaid|PartiallyPaid|Paid|Overdue]`, `origin [BuiltInErp|ExternalSync]`, `external_ref_id`)
  - `contracts` (`id`, `tenant_id`, `contract_no`, `title`, `counterparty_type [Customer|Supplier|Partner]`, `counterparty_name`, `counterparty_email`, `start_date`, `end_date`, `contract_value`, `status [Active|ExpiringSoon|Expired|Terminated]`, `document_id`)
  - `purchase_requests` & `purchase_request_items` (`id`, `tenant_id`, `request_no`, `supplier_id`, `warehouse_id`, `status [Draft|Approved|Ordered|PartiallyReceived|Received|Cancelled]`, `source [Manual|AiProposal]`, `total_qty`, `estimated_amount`, `reason`, `items...`)
  - `goods_receipts` & `goods_receipt_items` (`id`, `tenant_id`, `receipt_no`, `purchase_request_id`, `warehouse_id`, `supplier_id`, `received_at`, `received_by`, `notes`, `items(product_id, qty_received, unit_cost)`)
- **Import & Sync:**
  - `import_jobs` (`id`, `tenant_id`, `entity_type`, `file_storage_key`, `status [Previewed|Processing|Completed|Failed]`, `total_rows`, `inserted_rows`, `updated_rows`, `failed_rows`, `error_report_json`, `created_by`)

#### Quy tắc giao dịch Hybrid (Chống trừ đúp tồn kho & Khép kín vòng Kho)
1. **Khi dùng ERP tích hợp sẵn (`origin = 'BuiltInErp'`):**
   - **Bán hàng (`sales_orders`):** Khi chuyển từ `Draft -> Confirmed`, dịch vụ nghiệp vụ chạy trong một DB transaction: (a) chụp `unit_cost = products.cost_price` vào từng dòng `sales_order_items` và tính `total_cost`; (b) kiểm tra & trừ `inventory_balances.qty_on_hand` tại `warehouse_id`, ghi `inventory_transactions (OUT, ref_type = 'SalesOrder')`; (c) tự động sinh `invoices` (`status = 'Unpaid'`, `due_date` mặc định +15 ngày hoặc theo cấu hình). Nếu chuyển `Confirmed -> Cancelled`, tự động hoàn tồn (`IN`) và hủy hóa đơn chưa thanh toán.
   - **Nhập hàng khép kín (`purchase_requests -> goods_receipts`):** Khi `PurchaseRequest` đã ở trạng thái `Approved`/`Ordered` và hàng về kho, `WarehouseManager` hoặc `Owner` tạo **Phiếu nhập kho (`goods_receipts`)** (hỗ trợ nhập từng phần hoặc đủ) -> tự động cộng `inventory_balances.qty_on_hand`, ghi `inventory_transactions (IN, ref_type = 'GoodsReceipt')`, và cập nhật trạng thái `PurchaseRequest` sang `PartiallyReceived` / `Received`.
2. **Khi nạp/đồng bộ dữ liệu từ POS/ERP ngoài (`origin = 'ExternalSync'`):**
   - Import Excel/CSV và các endpoint `POST /api/v1/sync/products`, `/inventory`, `/orders`, `/invoices` (xác thực `X-API-Key`, idempotent theo `external_ref_id`/`sku`/`order_no`) **bỏ qua hoàn toàn** bước tự trừ tồn kho và tự sinh hóa đơn khi nạp đơn hàng, vì số liệu tồn kho (`/sync/inventory`) và hóa đơn (`/sync/invoices`) được đồng bộ trực tiếp theo nguồn chuẩn từ phần mềm ngoài.
   - Import Excel/CSV luôn chạy theo **2 bước**: Dry-run Preview (kiểm tra mapping cột & dòng lỗi) -> Xác nhận xử lý nền qua Hangfire kèm báo cáo dòng lỗi.

---

### 6.3. Phân Hệ Tài Liệu & Hybrid RAG (Document Vault)

#### Lược đồ bảng tài liệu & vector
- `documents` (`id`, `tenant_id`, `version_group_id`, `version_number`, `is_latest`, `title`, `file_name`, `mime_type`, `file_size_bytes`, `storage_key`, `sha256_hash`, `doc_type [Contract|Invoice|Sop|Policy|Other]`, `access_level`, `status [Pending|Indexing|Ready|PausedQuota|Failed]`, `page_count`, `error_message`, `uploaded_by`, `deleted_at`)
- `document_chunks` (`id`, `tenant_id`, `document_id`, `chunk_index`, `page_number`, `section_title`, `content`, `token_count`, `embedding vector(1536)`, `search_tsv tsvector`, `metadata_json`)
  - Chỉ mục: HNSW index trên `embedding` (`vector_cosine_ops`), GIN index trên `search_tsv`, B-tree index trên `(tenant_id, document_id)`.

#### Pipeline xử lý tài liệu & Vòng đời phiên bản
1. **Upload & Versioning:** Kiểm tra định dạng cho phép (`.pdf`, `.docx`), giới hạn 25MB/file, lưu vào MinIO theo đường dẫn `tenants/{tenant_id}/documents/{document_id}/{file_name}`. Nếu người dùng tải lên phiên bản mới của tài liệu hiện có (`version_group_id`), bản mới có `version_number + 1`, `is_latest = true` và khi lập chỉ mục xong sẽ chuyển bản cũ sang `is_latest = false` (bản cũ không còn xuất hiện trong tìm kiếm RAG mới nhưng vẫn giữ nguyên tham chiếu lịch sử cho `contracts.document_id`). Xóa tài liệu dùng **soft-delete (`deleted_at`)**.
2. **Bóc tách nội dung qua cổng `IDocumentParser`:**
   - File `.docx`: `DocumentFormat.OpenXml` giữ tiêu đề và chuyển bảng sang Markdown.
   - File `.pdf` text: `UglyToad.PdfPig` bóc text theo từng trang.
   - **Tự động xử lý PDF scan / hóa đơn ảnh:** Khi trang PDF có mật độ ký tự dưới ngưỡng (trang scan) hoặc có cờ "Hóa đơn/Bảng phức tạp", hệ thống render ảnh trang (`PDFtoImage`/SkiaSharp) và gọi **Vision LLM API** chuyển sang Markdown sạch (kiểm tra quota token trước khi gọi; nếu hết quota -> chuyển tài liệu sang `PausedQuota`). Cổng `IDocumentParser` cho phép cắm container OCR nội bộ (Docling/PaddleOCR) về sau mà không sửa nghiệp vụ.
   - *Gợi ý metadata hợp đồng:* Với tài liệu loại `Contract`, trích xuất gợi ý `contract_no`, `counterparty_name`, `start_date`, `end_date`, `contract_value` để người dùng 1-click lưu sang bảng `contracts`.
3. **Chunking & Indexing tiếng Việt:** Tách đoạn theo tiêu đề/bảng (500–800 tokens, overlap 100 tokens) giữ `page_number` & `section_title`. Gọi Embedding API lưu vào `embedding` và sinh `search_tsv` kết hợp `unaccent` tiếng Việt.

#### Truy xuất Hybrid RAG + Bảo vệ trích dẫn lịch sử
- **Pre-filtered Hybrid RRF:** Chạy song song tìm kiếm vector (`pgvector` top 20) và từ khóa (`ts_rank_cd` top 20), trộn bằng **Reciprocal Rank Fusion (RRF)** lấy top 6–8 đoạn, với điều kiện lọc cứng TRƯỚC khi xếp hạng:
  `d.tenant_id = @tenantId AND d.deleted_at IS NULL AND d.is_latest = true AND d.status = 'Ready' AND d.access_level = ANY(@allowedLevels)`.
- **Chống bịa đặt:** Nếu không có chunk đạt ngưỡng tin cậy, tool trả về kết quả rỗng kèm chỉ dẫn bắt buộc Agent trả lời *"Không tìm thấy thông tin phù hợp trong tài liệu nội bộ mà bạn có quyền truy cập"*.
- **Kiểm tra lại quyền trên lịch sử chat:** Khi người dùng mở lại lịch sử `chat_messages`, API đối chiếu lại `deleted_at` và `access_level` hiện tại của từng `document_id` trong danh sách trích dẫn; nếu tài liệu đã bị xóa hoặc bị siết quyền vượt quá vai trò người xem, đoạn trích và nút tải file sẽ được thay bằng `[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]`.

---

### 6.4. Phân Hệ AI Agent, Text-to-SQL An Toàn & Tự Động Vẽ Biểu Đồ

#### Kiến trúc AI Agent (`Semantic Kernel` + Tool Use)
Mỗi phiên trò chuyện (`chat_sessions`, `chat_messages`) chạy qua **Agent Orchestrator** có bộ nhớ hội thoại (10 lượt gần nhất + tóm tắt), giới hạn tối đa **5 vòng gọi tool**, và stream kết quả qua **SSE** gồm các sự kiện có kiểu rõ ràng: `status`, `token`, `citations`, `table_and_sql`, `chart`, `proposal`.

#### Danh sách 5 Plugin (Tools) của Agent
1. `SearchInternalDocuments`: Tra cứu Hybrid RAG có lọc ACL và phiên bản mới nhất.
2. `QueryBusinessMetrics`: Sinh và thực thi Text-to-SQL an toàn qua 6 lớp phòng thủ.
3. `BuildChartSpec`: Xuất đặc tả JSON biểu đồ (`line | bar | stacked_bar | pie | area | kpi`, `title`, `x_axis`, `series`, `unit_format`) được kiểm chứng schema trước khi Frontend render bằng ECharts.
4. `GetActiveAnomalies`: Lấy danh sách cảnh báo bất thường đang mở theo đúng phạm vi vai trò.
5. `CreateActionProposal`: Tạo bản nháp hành động ở trạng thái `PendingApproval` trong `action_proposals` (**tuyệt đối không** cấp tool ghi trực tiếp dữ liệu ERP hay gửi email thẳng cho Agent).

#### Cơ Chế Bảo Vệ 6 Lớp Cho Text-to-SQL (An Toàn Tuyệt Đối Ở Tầng PostgreSQL)
1. **Lớp 1 — Tầng Ngữ Nghĩa & Danh Mục View Theo Vai Trò:**
   Agent chỉ nhìn thấy DDL và từ điển nghiệp vụ tiếng Việt của các **SQL View phân tích (`vw_analytics_*`)** dành cho đúng vai trò người gọi:
   - `Owner`: `vw_revenue_daily`, `vw_profit_margin`, `vw_inventory_health`, `vw_stock_movements`, `vw_ar_aging`, `vw_contracts_status`, `vw_sales_by_rep`.
   - `Accountant`: `vw_revenue_daily`, `vw_profit_margin`, `vw_ar_aging`, `vw_contracts_status`.
   - `WarehouseManager`: `vw_inventory_health`, `vw_stock_movements`, `vw_product_velocity` *(không có cột `cost_price` hay doanh thu/lợi nhuận)*.
   - `SalesStaff`: `vw_my_sales_orders` *(lọc cứng `sales_rep_id = current_setting('app.current_user_id')::uuid`)* và `vw_product_catalog_stock` *(chỉ gồm `sale_price`, `qty_available`, không có `cost_price`)*.
2. **Lớp 2 — Kiểm duyệt tĩnh SQL (Static SQL Guardrail):**
   Từ chối mọi chuỗi nhiều lệnh (`;`), chỉ cho phép `SELECT`/`WITH`, chặn toàn bộ từ khóa ghi/hệ thống (`INSERT`, `UPDATE`, `DELETE`, `DROP`, `ALTER`, `TRUNCATE`, `GRANT`, `COPY`, `CREATE`, `SET`, `EXECUTE`, `pg_catalog`, `information_schema`), và xác nhận toàn bộ đối tượng được tham chiếu nằm trong allowlist View của vai trò.
3. **Lớp 3 — Phân Tách Quyền DB Với `analytics_view_owner` + 4 Read-Only Roles:**
   - Mọi `vw_analytics_*` được tạo với **`security_invoker = false`** và **`security_barrier = true`** (chống rò rỉ dữ liệu qua tối ưu hóa điều kiện lọc), thuộc sở hữu của role phi-superuser **`analytics_view_owner`** (role này **không có `BYPASSRLS`** và chỉ có `SELECT` trên bảng gốc).
   - Toàn bộ bảng gốc đều bật **`FORCE ROW LEVEL SECURITY`**, nên kể cả khi View chạy bằng quyền của `analytics_view_owner`, chính sách RLS theo `app.current_tenant_id` vẫn luôn được PostgreSQL cưỡng chế thực thi.
   - Tạo **4 read-only DB roles riêng biệt**: `ai_ro_owner`, `ai_ro_accountant`, `ai_ro_warehouse`, `ai_ro_sales`. Mỗi role chỉ được `GRANT SELECT` đúng trên các View trong phạm vi của mình và có **0 quyền trên mọi bảng gốc**. Ngay cả khi Lớp 2 bị lỗi, PostgreSQL vẫn chặn tuyệt đối `SalesStaff` đọc `vw_profit_margin` hoặc đọc bảng `users`.
4. **Lớp 4 — Giao Dịch Chỉ Đọc & Chuyển Role Động (`SET LOCAL ROLE`):**
   Truy vấn chạy qua connection pool riêng (`ai_connector` là thành viên của 4 role `ai_ro_*`, bản thân không có quyền đọc bảng nào):
   ```sql
   BEGIN TRANSACTION READ ONLY;
   SET LOCAL statement_timeout = '5000ms';
   SET LOCAL ROLE ai_ro_accountant; -- chuyển đúng theo vai trò JWT
   SET LOCAL app.current_tenant_id = '...';
   SET LOCAL app.current_user_id = '...';
   -- Thực thi câu SELECT đã bọc LIMIT 200
   COMMIT;
   ```
5. **Lớp 5 — Chống quá tải & Tự sửa lỗi có giới hạn:**
   Tự động bọc `LIMIT 200` và `statement_timeout = 5000ms`. Nếu PostgreSQL báo lỗi cú pháp/tên cột, Agent được tự sửa tối đa **1 lần**; nếu vẫn lỗi thì phản hồi rõ ràng đề nghị người dùng làm rõ câu hỏi.
6. **Lớp 6 — Nhật ký kiểm toán truy vấn (`ai_query_logs`):**
   Ghi toàn bộ câu hỏi gốc, SQL đã chạy, role DB sử dụng, thời gian chạy, số dòng và trạng thái cho phép/bị chặn.

---

### 6.5. Phân Hệ Phát Hiện Bất Thường & Cảnh Báo Tự Động

#### Vận hành độc lập với LLM (Deterministic SQL + C#)
Các bộ quét chạy định kỳ qua **Hangfire Recurring Jobs** (theo từng tenant hoạt động, tôn trọng `timezone` và ngưỡng cấu hình trong `tenant_alert_rules`). Toàn bộ logic phát hiện và sinh bản nháp đề xuất mặc định dùng **SQL + template C# tất định** — không tiêu thụ token LLM và không bao giờ ngừng chạy kể cả khi tenant hết quota token hoặc LLM API gián đoạn:

| Quy tắc cảnh báo (v1) | Tần suất quét | Logic phát hiện | Bản nháp đề xuất tự sinh (Template tất định) |
|---|---|---|---|
| **Tụt doanh thu bất thường** | Hàng ngày (07:30) | Doanh thu ngày hôm qua (hoặc 7 ngày) giảm > 30% (hoặc Z-score < -2.0) so với trung bình trượt 30 ngày cùng thứ (khi có ≥ 14 ngày dữ liệu). | Đề xuất `GenerateAndSendReport` (báo cáo phân tích tụt doanh thu theo sản phẩm/khách hàng) gửi `Owner`. |
| **Tồn kho dưới ngưỡng / Xả kho bất thường** | Mỗi 4 giờ | `qty_on_hand <= reorder_point`, HOẶC số ngày bán dự kiến còn lại (`qty_on_hand / avg_daily_sales_14d`) < `lead_time_days`. | Đề xuất `CreatePurchaseRequest` với số lượng gợi ý đủ bán 30 ngày. |
| **Hàng tồn chậm (Dead stock)** | Hàng tuần (Thứ 2) | Tồn kho > 0 và không có đơn bán trong 60 ngày gần nhất (cấu hình được). | Đề xuất `GenerateAndSendReport` danh sách hàng tồn chậm cho `Owner`. |
| **Hợp đồng sắp hết hạn** | Hàng ngày (08:00) | Hợp đồng `Active` có `end_date` còn ≤ 30 / 15 / 7 ngày. | Đề xuất `SendContractRenewalEmail` (soạn sẵn mẫu nhắc gia hạn theo thông tin hợp đồng). |
| **Công nợ / Hóa đơn quá hạn** | Hàng ngày (08:00) | Hóa đơn `Unpaid`/`PartiallyPaid` có `due_date < today` (hoặc sắp quá hạn 3 ngày với giá trị lớn). | Đề xuất `SendDebtReminderEmail` (soạn sẵn mẫu nhắc thanh toán cho kế toán/chủ DN duyệt). |

#### Chống spam & Kênh thông báo
- Mỗi cảnh báo trong bảng `anomalies` có `dedup_key` (ví dụ `LOW_STOCK:{product_id}:{yyyy-MM-ww}`) để không lặp lại cảnh báo trùng mỗi ngày; hỗ trợ trạng thái `Open`, `Acknowledged`, `Resolved`, `Snoozed` (tạm ẩn 7 ngày).
- Kênh đẩy thông báo qua cổng `INotificationChannel`: v1 hỗ trợ **In-App Realtime (SignalR)** và **Email qua hạ tầng gửi mail chung của nền tảng** (cấu hình tên hiển thị theo tên SME + `Reply-To` về `tenants.reply_to_email`); mở sẵn cổng cho Zalo OA / Telegram Bot về sau.

---

### 6.6. Phân Hệ Phê Duyệt (Human-in-the-Loop) & Nhật Ký Kiểm Toán

#### Vòng đời của Đề xuất hành động (`action_proposals`)
```text
[AI Agent hoặc Anomaly Scanner tạo bản nháp]
                     │
                     ▼
             ┌───────────────┐
             │PendingApproval│ ──(Quá hạn 7 ngày)──► [Expired]
             └───────┬───────┘
          (Từ chối)  │  (Người có quyền xem trước, chỉnh sửa & bấm Duyệt)
              ┌──────┴──────┐
              ▼             ▼
         [Rejected]    [Approved] ──► Hangfire Job thực thi (Idempotent)
                                            │
                                     ┌──────┴──────┐
                                     ▼             ▼
                                [Executed]     [Failed] (cho phép Retry)
```

#### 4 loại hành động hỗ trợ ở v1 (qua `IActionHandler`)
1. `CreatePurchaseRequest`: Tạo phiếu đề nghị nhập hàng (`purchase_requests`, trạng thái `Approved`). Người duyệt có thể chỉnh sửa số lượng/nhà cung cấp trước khi bấm Duyệt. Nếu tổng số lượng ≤ `warehouse_pr_max_qty_limit` thì `WarehouseManager` hoặc `Owner` đều duyệt được (màn hình `WarehouseManager` không hiển thị giá vốn/tổng tiền); nếu vượt hạn mức thì định tuyến thẳng 1 bước lên `Owner`.
2. `SendDebtReminderEmail`: Gửi email nhắc công nợ quá hạn tới khách hàng qua hạ tầng mail nền tảng (`Reply-To` về email SME); `Owner` hoặc `Accountant` xem trước, chỉnh sửa nội dung và duyệt.
3. `SendContractRenewalEmail`: Gửi email nhắc gia hạn hợp đồng tới đối tác; chỉ `Owner` xem trước, chỉnh sửa nội dung và duyệt.
4. `GenerateAndSendReport`: Tổng hợp báo cáo doanh thu/tồn kho/tồn chậm (PDF/Excel) kích hoạt theo yêu cầu từ Chat AI hoặc Cảnh báo bất thường và gửi email tới quản lý; `Owner` (hoặc `Accountant` với báo cáo tài chính) duyệt.

*(Lưu ý: Trên giao diện xem trước đề xuất, người dùng có thể bấm nút tùy chọn **"Nhờ AI viết lại câu chữ"** nếu còn quota token; việc duyệt & thực thi không phụ thuộc LLM.)*

#### Nhật ký kiểm toán bất biến (`audit_logs`)
Mọi thao tác nhạy cảm (cấp/khóa tenant, đăng nhập, đổi vai trò, tải/cập nhật/xóa tài liệu, import/sync dữ liệu, tạo phiếu nhập kho, truy vấn Text-to-SQL, tạo/duyệt/từ chối/thực thi đề xuất AI) đều ghi vào bảng `audit_logs` (chỉ `INSERT`, cấm `UPDATE`/`DELETE` từ tầng ứng dụng) với đầy đủ: `tenant_id`, `actor_user_id`, `actor_type [Human|AiSystem|PlatformAdmin]`, `action`, `entity_type`, `entity_id`, `payload_before_json`, `payload_after_json`, `ip_address`, `created_at`.

---

## 7. Cấu Trúc Thư Mục & Mã Nguồn Đề Xuất (Repository Structure)

```text
sme-ai-assistant/
├── docs/
│   └── superpowers/specs/                 # Tài liệu thiết kế & kế hoạch triển khai
├── database/
│   ├── scripts/
│   │   ├── 01_extensions_and_roles.sql    # pgvector, pg_trgm, unaccent, app_rw_role, analytics_view_owner, ai_connector, ai_ro_{4 roles}
│   │   ├── 02_rls_policies.sql            # ENABLE + FORCE ROW LEVEL SECURITY cho mọi bảng tenant-scoped
│   │   └── 03_analytical_views.sql        # Các vw_analytics_* (security_invoker=false, security_barrier=true) + GRANT theo 4 role
│   └── seed/                              # Dữ liệu mẫu (PlatformAdmin + 2 tenant SME demo, sản phẩm, đơn hàng, PDF/DOCX mẫu)
├── src/
│   ├── backend/
│   │   ├── SmeAssistant.sln
│   │   ├── SmeAssistant.Api/              # Entrypoint, REST Controllers/Minimal APIs, SSE Chat, SignalR Hub, Hangfire, Swagger
│   │   ├── SmeAssistant.SharedKernel/     # ITenantContext, Result<T>, BaseEntity, DomainEvents, Abstractions
│   │   └── Modules/
│   │       ├── IdentityTenancy/           # Auth JWT/Refresh, PlatformAdmin Portal API, Workspaces, Invitations, 4-Role RBAC, API Sync Keys
│   │       ├── ErpCore/                   # Products, Inventory, Orders (BuiltInErp vs ExternalSync), Invoices, PR, GoodsReceipt, Contracts, Import/Sync
│   │       ├── DocumentRag/               # MinIO Storage, Versioning/ACL, IDocumentParser (PdfPig/OpenXml/Vision), Chunking, Hybrid RRF
│   │       ├── AiAgent/                   # Semantic Kernel, 5 Plugins, Safe SQL Guardrail + 4 RO Roles, Chart Spec, Quota & Usage Tracker
│   │       └── AnomalyAutomation/         # Deterministic Hangfire Scanners, Alert Rules, Approval Queue, 4 IActionHandlers, Shared Email/SignalR, Audit
│   └── frontend/
│       ├── package.json
│       └── src/
│           ├── app/                       # Router, Auth/Workspace Switcher Provider, QueryClient, Layout Shell
│           ├── shared/                    # UI components (shadcn/ui), API client, SSE hook, ECharts wrapper, PDF Viewer
│           └── features/
│               ├── copilot/               # Giao diện Chat AI streaming + Biểu đồ động + Ngăn kéo xem trích dẫn PDF & SQL
│               ├── dashboard/             # Tổng quan theo vai trò (KPI, Doanh thu, Cảnh báo nóng, Việc chờ duyệt)
│               ├── documents/             # Kho tài liệu nội bộ, Upload/Versioning + gán ACL, Tiến độ đánh chỉ mục
│               ├── erp/                   # Sản phẩm, Tồn kho, Đơn hàng, Hóa đơn/Công nợ, Đề nghị nhập & Phiếu nhập kho, Hợp đồng, Wizard Import Excel
│               ├── alerts/                # Trung tâm cảnh báo bất thường & Cấu hình ngưỡng cảnh báo
│               ├── approvals/             # Hàng đợi phê duyệt hành động AI (xem trước, chỉnh sửa, Duyệt/Từ chối)
│               ├── settings/              # Thành viên & Lời mời Workspace, API Sync Keys, Audit Log & Hạn mức AI
│               └── platform-admin/        # Cổng PlatformAdmin: Cấp/khóa Workspace, Gán gói & Quota Token, Giám sát chi phí toàn hệ thống
├── tests/
│   ├── SmeAssistant.UnitTests/            # Test SQL Guardrail, Chunking, Deterministic Anomaly Rules, ERP Stock Logic, RBAC Policy
│   ├── SmeAssistant.IntegrationTests/     # Testcontainers PostgreSQL: kiểm chứng FORCE RLS, 4 ai_ro_* DB roles, RAG ACL & live redaction, Hybrid sync không trừ đúp
│   └── SmeAssistant.AiEval/               # Bộ câu hỏi chuẩn tiếng Việt (Golden Dataset) đo độ chính xác RAG & Text-to-SQL
├── infra/
│   ├── docker-compose.yml                 # api, frontend(nginx), postgres(pgvector), minio, redis, mailpit(dev)
│   ├── Dockerfile.backend
│   ├── Dockerfile.frontend
│   └── .env.example
└── README.md
```

---

## 8. Trải Nghiệm Người Dùng & Các Màn Hình Chính

### Màn hình trung tâm: Trợ Lý AI Copilot
```text
┌──────────────┬─────────────────────────────────────────┬────────────────────────┐
│ Thanh bên    │  Trợ lý AI — Workspace: Công ty Minh An │ Nguồn & Kiểm chứng     │
│              │                                         │                        │
│ + Chat mới   │ [Bạn]: Doanh thu 30 ngày qua thế nào và │ [Tab: Tài liệu | SQL]  │
│              │ hợp đồng với Đại lý Phát Đạt có điều    │                        │
│ Lịch sử:     │ khoản chiết khấu ra sao?                │ 📄 HD_PhatDat_2026.pdf │
│ • Tồn kho T11│                                         │    Trang 4 — Mục 3.2   │
│ • Công nợ    │ [AI]: Doanh thu 30 ngày đạt 1,42 tỷ đ   │    "...chiết khấu 5%   │
│              │ (-12% so với kỳ trước).                 │    khi doanh số quý    │
│ ──────────── │  ┌───────────────────────────────────┐  │    vượt 500 triệu..."  │
│ Điều hướng:  │  │ [Biểu đồ Đường: Doanh thu 30 ngày]│  │                        │
│ • Tổng quan  │  └───────────────────────────────────┘  │ [Mở xem trang 4 PDF]   │
│ • Kho & Bán  │ Theo Hợp đồng Phát Đạt [1], mức chiết   │                        │
│ • Tài liệu   │ khấu là 5% nếu doanh số quý > 500tr.    │ ────────────────────── │
│ • Cảnh báo(3)│                                         │ 🔍 SQL đã chạy (42ms)  │
│ • Chờ duyệt(2│  ┌───────────────────────────────────┐  │ SELECT day, revenue... │
│ • Cài đặt    │  │ ⚡ Đề xuất AI: Xuất báo cáo gửi   │  │ FROM vw_revenue_daily  │
│              │  │    email chi tiết 30 ngày         │  │ LIMIT 200              │
│              │  │ [Xem & Duyệt ngay]                │  │                        │
│              │  └───────────────────────────────────┘  │                        │
└──────────────┴─────────────────────────────────────────┴────────────────────────┘
```

### Các màn hình vận hành cốt lõi khác
- **Tổng quan (Dashboard):** Thẻ KPI theo vai trò, danh sách Cảnh báo bất thường ưu tiên cao và Hộp việc đang chờ duyệt ngay đầu trang.
- **Kho Tài liệu (Document Vault):** Tải file kéo-thả, tải phiên bản mới cho tài liệu cũ, chọn loại tài liệu & mức phân quyền ACL, theo dõi tiến độ (`Pending` -> `Ready` / `PausedQuota`), xem trực tiếp PDF gốc.
- **Quản trị Nghiệp vụ & Import (ERP Hub):** Sản phẩm, Tồn kho, Đơn hàng (ẩn giá với `WarehouseManager`), Hóa đơn/Công nợ, Đề nghị nhập hàng & Phiếu nhập kho (Goods Receipt), Hợp đồng, Wizard Import Excel 2 bước và quản lý API Sync Keys.
- **Hàng đợi Phê duyệt (Approval Inbox):** Hiển thị rõ lý do đề xuất (gắn link cảnh báo/đoạn chat gốc), cho phép chỉnh sửa trực tiếp nội dung email hoặc số lượng nhập hàng trước khi bấm **Duyệt** hoặc **Từ chối**.
- **Cổng Quản trị Nền tảng (`/admin` — chỉ `PlatformAdmin`):** Danh sách Workspace SME, tạo/tạm khóa Workspace, cấp gói & `monthly_token_quota`, xem tổng chi phí token theo tenant và link Hangfire Dashboard.

---

## 9. Vận Hành Production, Bảo Mật & Kiểm Thử

### Bảo mật & Kiểm soát chi phí AI
- **Xác thực:** JWT Access Token ngắn hạn (15 phút) + Refresh Token xoay vòng (HttpOnly Cookie), băm mật khẩu bằng Argon2id/BCrypt.
- **Chống Prompt Injection:** Nội dung trích từ tài liệu RAG và dữ liệu DB luôn được bọc trong thẻ phân cách dữ liệu (`<internal_document_context>...</internal_document_context>`) kèm chỉ thị hệ thống coi chúng là dữ liệu thuần, không thực thi lệnh nằm trong tài liệu.
- **Quản lý Hạn mức Token theo Tenant (`ai_usage_logs`):** Ghi `prompt_tokens`, `completion_tokens`, `embedding_tokens`, `estimated_cost_usd` theo từng tenant.
  - Ở ngưỡng **80%**: gửi cảnh báo cho `Owner` và `PlatformAdmin`.
  - Ở ngưỡng **100%**: chặn mềm các tác vụ tiêu thụ LLM (Chat Copilot, Vision OCR, Embedding — tài liệu mới chuyển `PausedQuota` chờ cấp thêm quota hoặc sang chu kỳ mới); **không ảnh hưởng** nghiệp vụ ERP, Hangfire Anomaly Scanners hay việc duyệt/thực thi các đề xuất từ template tất định.
- **Giới hạn tần suất (Rate Limiting):** ASP.NET Core Rate Limiter kết hợp Redis phân tách theo `tenant_id` và `user_id` (đặc biệt chặt với endpoint Chat AI và Upload tài liệu).

### Giám sát & Sao lưu
- Logging có cấu trúc bằng **Serilog** + **OpenTelemetry** (trace xuyên suốt HTTP request -> Semantic Kernel tool call -> PostgreSQL query -> Hangfire job).
- Hangfire Dashboard bảo vệ riêng cho `PlatformAdmin`.
- Sao lưu định kỳ: `pg_dump` tự động hằng ngày cho PostgreSQL + bật versioning/backup cho bucket MinIO/S3.

### Chiến lược kiểm thử bắt buộc trước khi đưa vào sử dụng
1. **Bộ kiểm thử bảo mật & nghiệp vụ tự động (Integration Tests với Testcontainers PostgreSQL):**
   - Chứng minh Tenant A không thể đọc dữ liệu ERP, tài liệu RAG hay kết quả Text-to-SQL của Tenant B ở mọi endpoint (xác nhận `FORCE RLS`).
   - Chứng minh 4 DB role `ai_ro_*` bị PostgreSQL từ chối trực tiếp khi truy vấn bảng gốc hoặc View ngoài quyền (ví dụ `ai_ro_sales` bị chặn truy cập `vw_profit_margin` và bảng `users`).
   - Chứng minh `WarehouseManager` không nhận bất kỳ trường `cost_price`/`total_amount` nào ở API Đơn hàng và Duyệt PR; lịch sử chat tự động ẩn trích dẫn khi tài liệu bị xóa hoặc bị nâng mức ACL.
   - Chứng minh đơn hàng `BuiltInErp` trừ kho & hoàn kho chính xác, còn đơn hàng `ExternalSync` không bao giờ trừ kho đúp.
2. **Bộ đánh giá chất lượng AI (AI Evaluation Harness):**
   - Tập 30–50 câu hỏi tiếng Việt chuẩn mẫu trên bộ dữ liệu SME giả lập (gồm câu hỏi RAG có đáp án, câu hỏi RAG *không có* trong tài liệu để đo chống bịa, và câu hỏi Text-to-SQL đa dạng cho cả 4 vai trò) chạy tự động mỗi khi chỉnh prompt hoặc đổi mô hình LLM.

---

## 10. Lộ Trình Triển Khai Đề Xuất (Phased Delivery)

Triển khai theo **5 giai đoạn độc lập có sản phẩm chạy thật sau mỗi giai đoạn**:
1. **Giai đoạn 1 — Nền tảng, PlatformAdmin & ERP Khép Kín:** Khung Modular Monolith .NET 8, PostgreSQL + `FORCE RLS`, Auth + `PlatformAdmin` Portal + Invitations + 4 vai trò RBAC, toàn bộ bảng & màn hình ERP (kèm luồng tự trừ kho/sinh hóa đơn cho `BuiltInErp` và Phiếu nhập kho `GoodsReceipt`), Wizard Import Excel 2 bước, Docker Compose.
2. **Giai đoạn 2 — Kho Tài Liệu & Hybrid RAG:** MinIO storage, Document Versioning & ACL, Hangfire ingestion pipeline (`PdfPig`/`OpenXml` + Vision LLM fallback + `PausedQuota`), `pgvector` + FTS Hybrid RRF Search, giao diện Chat RAG kèm khung xem trích dẫn PDF & live ACL redaction.
3. **Giai đoạn 3 — AI Agent, Text-to-SQL 6 Lớp & Biểu Đồ:** `analytics_view_owner`, `vw_analytics_*` (`security_barrier=true`), 4 read-only DB roles (`ai_ro_*`), bộ kiểm duyệt tĩnh SQL, Semantic Kernel Orchestrator streaming SSE, tự động vẽ biểu đồ ECharts + chế độ xem kiểm chứng SQL.
4. **Giai đoạn 4 — Cảnh Báo Bất Thường & Phê Duyệt (Human-in-the-Loop):** 5 bộ quét bất thường tất định trên Hangfire, thông báo Realtime SignalR + Email nền tảng (`Reply-To` theo SME), Hàng đợi phê duyệt với 4 `IActionHandler` (`CreatePurchaseRequest`, `SendDebtReminderEmail`, `SendContractRenewalEmail`, `GenerateAndSendReport`) và Audit Log bất biến.
5. **Giai đoạn 5 — Cứng Hóa Production & Đánh Giá AI:** Bộ kiểm thử bảo mật đa tenant & RBAC tự động, AI Evaluation Harness, quản lý hạn mức token 80%/100%, API Sync Keys cho tích hợp POS/ERP ngoài, tối ưu hiệu năng và tài liệu vận hành triển khai thật.

---

## 11. Phạm Vi Để Mở Cho Người Triển Khai (Left to the Builder)

- Cụ thể nhà cung cấp LLM API & Embedding khởi điểm (OpenAI GPT-4o/4o-mini, Google Gemini 2.5, hay Azure OpenAI) và cơ chế lưu secret trên môi trường triển khai (Docker Secrets / Vault / Environment Variables).
- Thư viện cụ thể để xuất file Excel/PDF báo cáo (`ClosedXML` + `QuestPDF` là gợi ý phù hợp trong hệ sinh thái .NET).
- Thiết kế chi tiết bảng màu, typography, bố cục responsive trên nền TailwindCSS + shadcn/ui.
- Cấu hình cụ thể cho môi trường CI/CD (GitHub Actions / GitLab CI) và hạ tầng máy chủ triển khai thực tế.
