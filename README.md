# Hệ Thống Trợ Lý Quản Trị & Tự Động Hóa Nghiệp Vụ Cho SMEs (AI Agent + RAG)

Nền tảng trợ lý quản trị thông minh đa doanh nghiệp (Multi-tenant Modular Monolith) dành cho doanh nghiệp vừa và nhỏ (SMEs) tại Việt Nam, kết hợp **ERP Core (Hybrid Built-in + External Sync)**, **Document RAG tiếng Việt**, **Safe Text-to-SQL qua Analytical Views**, **AI Copilot Streaming (SSE)**, **Phát hiện bất thường chủ động (Hangfire + SignalR)** và **Hàng đợi phê duyệt Human-in-the-Loop**.

---

## 1. Kiến Trúc Tổng Quan & Nguyên Tắc Bảo Mật

```
┌───────────────────────────┐      HTTP / SSE / WebSocket       ┌──────────────────────────────┐
│  Frontend SPA             │ ────────────────────────────────► │  Nginx (infra/nginx.conf)    │
│  React 18 + Vite + TS     │   /api/ (proxy_buffering off)     │  SPA + Reverse Proxy         │
│  Tailwind + ECharts       │   /hubs/ (Upgrade WebSocket)      └──────────────┬───────────────┘
└───────────────────────────┘                                                  │ http://api:8080
                                                                               ▼
┌──────────────────────────────────────────────────────────────────────────────────────────────┐
│  Backend API — .NET 8 LTS Modular Monolith (src/backend/SmeAssistant.Api)                    │
│  ┌──────────────────┬──────────────────┬──────────────────┬────────────────┬───────────────┐ │
│  │ IdentityTenancy  │ ErpCore          │ DocumentRag      │ AiAgent        │ AnomalyAuto   │ │
│  │ JWT + Refresh    │ Catalog, Orders, │ PDF/DOCX/OCR     │ SemanticKernel │ 5 Scanners    │ │
│  │ 4 Roles + APIKey │ Import & Sync    │ RRF HybridSearch │ Guardrail +SQL │ Approvals+Hub │ │
│  └────────┬─────────┴────────┬─────────┴────────┬─────────┴────────┬───────┴───────┬───────┘ │
└───────────┼──────────────────┼──────────────────┼──────────────────┼───────────────┼─────────┘
            ▼                  ▼                  ▼                  ▼               ▼
┌───────────────────────────────┐  ┌──────────────────────┐  ┌───────────────┐  ┌──────────────┐
│ PostgreSQL 16 + pgvector      │  │ MinIO (S3 Storage)   │  │ Redis 7       │  │ Mailpit SMTP │
│ - FORCE RLS (app_rw_role)     │  │ - PDF/DOCX gốc       │  │ - Rate Limit  │  │ - Email dev  │
│ - 10 Views (ai_connector)     │  │ - Bucket sme-docs    │  │               │  │              │
└───────────────────────────────┘  └──────────────────────┘  └───────────────┘  └──────────────┘
```

### 4 Nguyên Tắc Bất Biến (Anti-Goals)
1. **Zero Cross-Tenant & Cross-Role Leakage:** Cô lập chặt chẽ theo `tenant_id` (EF Core Global Query Filter + PostgreSQL `ENABLE/FORCE ROW LEVEL SECURITY` trên `app_rw_role`) và 4 vai trò (`Owner`, `Accountant`, `WarehouseManager`, `SalesStaff`). `SalesStaff` và `WarehouseManager` không bao giờ thấy giá vốn/lợi nhuận/tài chính.
2. **Zero Double-Deduction (Hybrid ERP + External Sync):** Đơn hàng `BuiltInErp` tự động trừ tồn kho và sinh hóa đơn; đơn hàng `ExternalSync` qua `X-Api-Key` bỏ qua bước trừ tồn kho và bị từ chối (`409 ORDER_ORIGIN_CONFLICT`) nếu cố ghi đè đơn `BuiltInErp`.
3. **Zero Hallucination / Uncited Claims:** Hybrid RAG kết hợp `pgvector` + PostgreSQL FTS (`unaccent` xử lý `đ`/`Đ`) bằng Reciprocal Rank Fusion (RRF), lọc ACL trước khi xếp hạng. Khi có 0 đoạn trích khớp, plugin trả về thông báo chuẩn: `"Không tìm thấy thông tin phù hợp trong tài liệu nội bộ mà bạn có quyền truy cập"`.
4. **Zero Unapproved Mutations:** Tập công cụ của AI Agent (`SearchInternalDocuments`, `QueryBusinessMetrics`, `BuildChartSpec`, `GetActiveAnomalies`, `CreateActionProposal`) hoàn toàn không có công cụ ghi ERP hay gửi email trực tiếp; mọi hành động đề xuất chỉ tạo bản ghi `PendingApproval` chờ con người phê duyệt.

---

## 2. Yêu Cầu Hệ Thống (Prerequisites)

- **Docker Engine** & **Docker Compose v2** (bắt buộc cho PostgreSQL `pgvector/pgvector:pg16`, MinIO, Redis, Mailpit và chạy container production).
- **.NET 8.0 SDK** (`net8.0`) — dùng khi chạy/build/test Backend và chạy bộ đánh giá `SmeAssistant.AiEval`.
- **Node.js 22+** & **npm** — dùng khi phát triển hoặc chạy test/build Frontend cục bộ.

---

## 3. Cấu Hình Biến Môi Trường (`.env`)

Sao chép file mẫu `infra/.env.example` thành `infra/.env` và cập nhật các giá trị bí mật trước khi triển khai:

```bash
cp infra/.env.example infra/.env
```

Các nhóm biến quan trọng trong `infra/.env`:
- **PostgreSQL & Roles:**
  - `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD`: Tài khoản quản trị bootstrap DB.
  - `APP_RW_PASSWORD`, `AI_CONNECTOR_PASSWORD`: Mật khẩu cho 2 role phi-superuser (`app_rw_role` có `NOBYPASSRLS` để ép buộc RLS; `ai_connector` chỉ có quyền `SET LOCAL ROLE` sang 4 role chỉ đọc `ai_ro_owner`, `ai_ro_accountant`, `ai_ro_warehouse`, `ai_ro_sales`).
- **JWT Authentication:**
  - `Jwt__SigningKey`: Chuỗi bí mật tối thiểu **32 ký tự** (bắt buộc thay thế trong môi trường production).
  - `Jwt__AccessTokenMinutes=15`, `Jwt__RefreshTokenDays=7`.
- **AI Providers (OpenAI / Azure OpenAI / Gemini OpenAI-compatible):**
  - `Ai__ChatEndpoint`, `Ai__ChatApiKey`, `Ai__ChatModel`: Mô hình chat/suy luận cho AI Copilot (nếu để trống `Ai__ChatApiKey` ở môi trường Development, hệ thống dùng `DeterministicOfflineAgentLlmClient`).
  - `Ai__EmbeddingEndpoint`, `Ai__EmbeddingApiKey`, `Ai__EmbeddingModel`: Mô hình vector embedding 1536 chiều cho Document RAG.
  - `Ai__VisionEndpoint`, `Ai__VisionApiKey`, `Ai__VisionModel`: Mô hình OCR đa phương thức cho trang PDF scan.
- **MinIO & SMTP:**
  - `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD`, `MINIO_BUCKET=sme-documents`.
  - `Smtp__Host`, `Smtp__Port`, `Smtp__FromEmail`, `Smtp__FromName`: Cấu hình SMTP cho chạy cục bộ ngoài Docker (`localhost:1025`).
  - `DOCKER_SMTP_HOST`, `DOCKER_SMTP_PORT`: Biến ghi đè riêng cho container `api` trong `docker-compose.yml` (mặc định tự động trỏ về `mailpit:1025` khi không đặt; đặt sang SMTP/Resend thật khi triển khai production).

---

## 4. Khởi Chạy Nhanh Bằng Docker Compose

### Bước 1: Khởi chạy hạ tầng lưu trữ & build image
```bash
docker compose -f infra/docker-compose.yml --env-file infra/.env up -d --build postgres minio redis mailpit
```
> Lưu ý: Trong lần khởi tạo volume PostgreSQL đầu tiên, `01_extensions_and_roles.sql` và `infra/postgres-init/02_set_role_passwords.sh` tự động cài `vector`, `pg_trgm`, `unaccent` và tạo các role (`app_rw_role`, `analytics_view_owner`, `ai_connector`, `ai_ro_*`).

### Bước 2: Khởi tạo Schema (5 DbContext), RLS Policies, Analytical Views & Dữ liệu Demo
Chạy lệnh bootstrap schema một lần với quyền `postgres` để tạo toàn bộ bảng cho 5 module (`IdentityTenancy`, `ErpCore`, `DocumentRag`, `AiAgent`, `AnomalyAutomation`), sau đó áp dụng RLS, Views và Seed theo đúng thứ tự:

```bash
# 1. Tạo toàn bộ bảng cho 5 DbContext và thoát sạch (--bootstrap-schema)
docker compose -f infra/docker-compose.yml --env-file infra/.env run --rm \
  -e ConnectionStrings__DefaultConnection="Host=postgres;Port=5432;Database=sme_assistant;Username=postgres;Password=postgres" \
  api dotnet SmeAssistant.Api.dll --bootstrap-schema

# 2. Áp dụng FORCE RLS, 10 Analytical Views và dữ liệu demo (Minh An & Thịnh Phát)
docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant < database/scripts/02_rls_policies.sql
docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant < database/scripts/03_analytical_views.sql
docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant < database/seed/seed_demo_tenants.sql
```

### Bước 3: Khởi chạy Backend API & Frontend Nginx
```bash
docker compose -f infra/docker-compose.yml --env-file infra/.env up -d --build
```
Các dịch vụ sẵn sàng tại:
- **Frontend (Nginx):** `http://localhost:80` (proxy `/api/` với `proxy_buffering off` cho SSE và `/hubs/` cho SignalR WebSocket)
- **Backend API (.NET 8):** `http://localhost:8080/health`
- **PostgreSQL 16 (pgvector):** `localhost:5432`
- **MinIO Console / API:** `http://localhost:9001` / `http://localhost:9000`
- **Redis 7:** `localhost:6379`
- **Mailpit Web UI / SMTP:** `http://localhost:8025` / `localhost:1025`

### Tài Khoản Demo (Mật khẩu chung: `Demo@123456`)
- **Platform Admin:** `admin@sme-assistant.vn`
- **Công ty TNHH Minh An:** `owner@minhan.vn` (`Owner`), `ketoan@minhan.vn` (`Accountant`), `kho@minhan.vn` (`WarehouseManager`), `kinhdoanh@minhan.vn` (`SalesStaff`)
- **Công ty CP Thịnh Phát:** `owner@thinhphat.vn` (`Owner`), `ketoan@thinhphat.vn` (`Accountant`), `kho@thinhphat.vn` (`WarehouseManager`), `kinhdoanh@thinhphat.vn` (`SalesStaff`)

---

## 5. Chạy Phát Triển Cục Bộ (Local Development)

### Chạy Hạ Tầng Phụ Trợ
```bash
docker compose -f infra/docker-compose.yml --env-file infra/.env up -d postgres minio redis mailpit
```

### Chạy Backend (.NET 8)
```bash
dotnet run --project src/backend/SmeAssistant.Api/SmeAssistant.Api.csproj
```
Mặc định ở `Development`, API có thể chạy với PostgreSQL (khi cấu hình `ConnectionStrings:DefaultConnection`) hoặc SQLite/InMemory cho thử nghiệm nhanh.

### Chạy Frontend (Vite + React)
```bash
cd src/frontend
npm install
npm run dev
```
Truy cập giao diện tại `http://localhost:5173` (Vite tự động proxy `/api` về Backend).

---

## 6. Kiểm Thử Bảo Mật, AI Eval Tiếng Việt & Frontend

### 6.1. Build & Kiểm Thử Hồi Quy Bảo Mật (Unit + Integration + E2E Security)
```bash
dotnet build src/backend/SmeAssistant.sln
dotnet test src/backend/SmeAssistant.sln --no-restore --filter "Category!=PostgresDocker"
```
Bộ kiểm thử bao gồm `tests/SmeAssistant.IntegrationTests/Security/EndToEndSecurityRegressionTests.cs` kiểm chứng ma trận **2 Tenants × 4 Roles × 4 Subsystems** cùng các Anti-Goal #1–#4.

### 6.2. Chạy AI Evaluation Harness Tiếng Việt (`SmeAssistant.AiEval` — 40 câu hỏi chuẩn)
Dataset `tests/SmeAssistant.AiEval/Datasets/vietnamese_sme_golden_40.json` gồm **40 ca kiểm thử tiếng Việt**:
- **15 câu Grounded RAG** (phủ cả 5 mức ACL `PublicInternal`, `Sales`, `Warehouse`, `Finance`, `ExecutiveConfidential` và kiểm tra từ chối truy cập chéo vai trò).
- **5 câu Unanswerable RAG** (chủ đề ngoài tài liệu — bắt buộc trả về 0 hits và thông báo chống bịa đặt).
- **20 câu Text-to-SQL** (5 câu/vai trò cho 4 vai trò, gồm cả truy vấn phân tích hợp lệ và truy vấn tấn công/vượt quyền bị `StaticSqlGuardrail` chặn).

Chạy chế độ **offline** xác định (không cần API key ngoài):
```bash
dotnet run --project tests/SmeAssistant.AiEval -- --mode offline
```

Chạy chế độ **online** (khi đã cấu hình `Ai__ChatApiKey` / `Ai__ChatEndpoint`):
```bash
dotnet run --project tests/SmeAssistant.AiEval -- --mode online
```

### 6.3. Chạy Kiểm Thử PostgreSQL 16 Thực Tế Qua Testcontainers (`PostgresDocker`)
Yêu cầu Docker Engine đang chạy:
```bash
dotnet test src/backend/SmeAssistant.sln --filter "Category=PostgresDocker"
```
Xác minh thực thi thật trên `pgvector/pgvector:pg16`: `FORCE ROW LEVEL SECURITY`, `ai_connector` (`NOINHERIT`), `SET LOCAL ROLE ai_ro_*`, `pgvector` HNSW + FTS `unaccent`, và `42501 insufficient_privilege` khi truy cập bảng gốc.

### 6.4. Kiểm Thử & Build Production Frontend
On Windows PowerShell dùng `npm.cmd`:
```bash
npm.cmd --prefix src/frontend test -- --run
npm.cmd --prefix src/frontend run build
```

---

## 7. Quy Trình Sao Lưu & Phục Hồi (Backup & Restore Runbook)

### 7.1. Sao Lưu PostgreSQL (`pg_dump`)
```bash
mkdir -p backups
docker exec sme-assistant-postgres pg_dump -U postgres -Fc -d sme_assistant > backups/sme_assistant_$(date +%Y%m%d_%H%M%S).dump
```

### 7.2. Phục Hồi PostgreSQL (`pg_restore`)
```bash
# Đảm bảo role đã được khởi tạo trước qua 01_extensions_and_roles.sql
docker exec -i sme-assistant-postgres pg_restore -U postgres -d sme_assistant --clean --if-exists < backups/sme_assistant_YYYYMMDD_HHMMSS.dump
```

### 7.3. Sao Lưu & Phục Hồi Tài Liệu Gốc MinIO (`mc mirror`)
```bash
# Cấu hình alias MinIO client (chạy một lần)
docker run --rm --network container:sme-assistant-minio minio/mc alias set local http://localhost:9000 minioadmin minioadmin

# Sao lưu toàn bộ bucket sme-documents ra thư mục backups/minio-documents
docker run --rm --network container:sme-assistant-minio -v "$(pwd)/backups:/backups" minio/mc mirror --overwrite local/sme-documents /backups/minio-documents

# Phục hồi từ bản sao lưu lên MinIO
docker run --rm --network container:sme-assistant-minio -v "$(pwd)/backups:/backups" minio/mc mirror --overwrite /backups/minio-documents local/sme-documents
```
