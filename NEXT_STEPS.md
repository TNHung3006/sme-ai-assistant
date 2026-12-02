# Checklist Bước Tiếp Theo (Hôm Sau Chạy Docker, Test Thật & Push GitHub)

Hiện trạng dự án trên nhánh **`feature/sme-ai-assistant`** (đã hoàn tất 16/16 task + tổng duyệt toàn nhánh):
- ✅ Backend `.NET 8` (5 module: `IdentityTenancy`, `ErpCore`, `DocumentRag`, `AiAgent`, `AnomalyAutomation`): build `0 warnings / 0 errors`, **112/112 UnitTests** + **102/102 IntegrationTests** (non-Docker) PASS.
- ✅ AI Evaluation Harness tiếng Việt (`SmeAssistant.AiEval --mode offline`): **40/40 PASS (100%)**.
- ✅ Frontend `React 18 + TypeScript + Vite + ECharts`: **33/33 Vitest** + `tsc` & `vite build` PASS.
- ⏳ **Chưa chạy do máy chưa cài Docker:** chạy container thực tế (`docker compose up`), test `[Trait("Category", "PostgresDocker")]` trên PostgreSQL 16 thật, gắn LLM API key thật (nếu muốn chat AI online), và push lên GitHub.

---

## Bước 1: Cài Docker Desktop trên Windows
1. Tải và cài **Docker Desktop for Windows** (bật WSL 2 backend).
2. Khởi động Docker Desktop đến khi trạng thái báo **Engine running**, sau đó mở PowerShell kiểm tra:
   ```powershell
   docker --version
   docker compose version
   ```

---

## Bước 2: Tạo file `infra/.env`
Chạy từ thư mục gốc dự án:
```powershell
Copy-Item infra/.env.example infra/.env
```
Mở `infra/.env` kiểm tra/cập nhật:
- `Jwt__SigningKey`: đặt chuỗi bí mật bất kỳ dài **≥ 32 ký tự**.
- `APP_RW_PASSWORD` và `AI_CONNECTOR_PASSWORD`: giữ mặc định khi test local hoặc đổi mật khẩu mạnh khi deploy thật.
- **Nếu muốn chat AI thật (Online LLM):** điền `Ai__ChatApiKey`, `Ai__EmbeddingApiKey`, `Ai__VisionApiKey` (OpenAI hoặc Gemini OpenAI-compatible). *(Nếu để trống khi chạy `Development`, hệ thống vẫn chạy được ở chế độ offline fallback để test giao diện & luồng nghiệp vụ.)*

---

## Bước 3: Khởi chạy toàn bộ hệ thống bằng Docker Compose
Chạy lần lượt 3 lệnh sau trong PowerShell tại thư mục gốc dự án:

```powershell
# 3.1. Bật PostgreSQL 16 (pgvector), MinIO, Redis, Mailpit
docker compose -f infra/docker-compose.yml --env-file infra/.env up -d --build postgres minio redis mailpit

# 3.2. Khởi tạo toàn bộ bảng cho 5 DbContext (chạy 1 lần với tài khoản postgres)
docker compose -f infra/docker-compose.yml --env-file infra/.env run --rm `
  -e ConnectionStrings__DefaultConnection="Host=postgres;Port=5432;Database=sme_assistant;Username=postgres;Password=postgres" `
  api --bootstrap-schema

# 3.3. Nạp FORCE RLS, 10 Analytical Views và dữ liệu demo (Minh An & Thịnh Phát)
Get-Content -Raw database/scripts/02_rls_policies.sql | docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant
Get-Content -Raw database/scripts/03_analytical_views.sql | docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant
Get-Content -Raw database/seed/seed_demo_tenants.sql | docker exec -i sme-assistant-postgres psql -U postgres -d sme_assistant

# 3.4. Khởi chạy Backend API + Frontend Nginx
docker compose -f infra/docker-compose.yml --env-file infra/.env up -d --build
```

### Truy cập kiểm thử trên trình duyệt
- **Ứng dụng Web (Frontend + Nginx):** `http://localhost`
- **API Healthcheck:** `http://localhost:8080/health`
- **MinIO Console (xem file PDF/DOCX):** `http://localhost:9001` (`minioadmin` / `minioadmin`)
- **Mailpit (xem email nhắc nợ/gia hạn hợp đồng gửi ra):** `http://localhost:8025`

### Tài khoản Demo (Mật khẩu chung: `Demo@123456`)
- **Platform Admin:** `admin@sme-assistant.vn` (trang `/admin` + `/hangfire`)
- **Công ty TNHH Minh An:** `owner@minhan.vn`, `ketoan@minhan.vn`, `kho@minhan.vn`, `kinhdoanh@minhan.vn`
- **Công ty CP Thịnh Phát:** `owner@thinhphat.vn`, `ketoan@thinhphat.vn`, `kho@thinhphat.vn`, `kinhdoanh@thinhphat.vn`

---

## Bước 4: Chạy bộ kiểm thử PostgreSQL 16 thật (`PostgresDocker`)
Khi Docker Desktop đang chạy, xác minh toàn bộ `FORCE RLS`, `analytics_view_owner`, 4 DB role `ai_ro_*` và trigger bất biến `audit_logs` trên PostgreSQL 16 thật:

```powershell
dotnet test src/backend/SmeAssistant.sln --filter "Category=PostgresDocker"
```

*(Tùy chọn — nếu đã cấu hình API key LLM thật trong môi trường, có thể chạy đánh giá AI online:)*
```powershell
dotnet run --project tests/SmeAssistant.AiEval -- --mode online
```

---

## Bước 5: Đẩy mã nguồn lên GitHub
1. Tạo repository trống trên GitHub (không tích tạo README/`.gitignore`).
2. Chạy trong PowerShell tại thư mục gốc dự án (thay `<URL_REPO_GITHUB>` bằng link repo của bạn):

```powershell
# Đổi nhánh chính sang main (hoặc giữ nguyên feature/sme-ai-assistant nếu muốn tạo PR)
git branch -M main

# Gắn remote và push
git remote add origin <URL_REPO_GITHUB>
git push -u origin main
```

*(Lưu ý: File `infra/.env` đã có trong `.gitignore` nên tuyệt đối không bị lộ secret khi push lên GitHub.)*
