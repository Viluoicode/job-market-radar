# Job Market Radar — Sprint Plan

> Biến pipeline P2 (Job-Market-Pipeline-cloud) thành sản phẩm web **public**: xu hướng tuyển kỹ sư toàn cầu và job remote cho sinh viên VN, upload CV để match job.

**Team:** 1 dev (Hehe) · **Thời lượng:** 4 sprint × 1 tuần · **Bắt đầu:** 30/11/2026 → **Demo:** 27/12/2026
**Giả định capacity:** ~20h/tuần (học + FCJ + khóa luận song song) → plan ở mức **~15h/tuần (75%)**, 5h buffer.
**Đơn vị ước lượng:** giờ (h).

## Điều chỉnh sau khi kiểm tra dữ liệu (26/11/2026)

| Plan gốc | Thực tế | Quyết định |
|---|---|---|
| "Thị trường IT VN" | Nguồn là API ATS quốc tế; TopCV/ITviec không có API công khai | Định vị: **xu hướng tuyển kỹ sư toàn cầu + job remote** |
| Gold có skill, lương, description | Chưa có | Bước 0 ở repo pipeline: thêm `job_detail` + `skill_demand` (đã chạy thật 26/11) |
| Lương theo level | 38% tin có lương, 19% ghi rõ theo năm; Gold không có level | Level tách từ title; API trả kèm `coverage`; level < 5 tin không hiện percentile |
| Loader đọc parquet Gold từ S3 | Gold là Iceberg: đọc file trực tiếp lẫn file cũ, bỏ qua snapshot đã pin | Loader đọc marker + Athena `FOR VERSION AS OF`, dùng reader role chỉ đọc |
| `trend_snapshots` tổng hợp theo tuần | Gold có `skill_demand` theo ngày | Lưu theo ngày, API gom theo tuần (ISO, thứ Hai) |
| App Runner cho API (S2) | App Runner đóng với khách hàng mới từ 30/4/2026 | API trên Lambda sau CloudFront, RDS private ([ADR 002](docs/adr/002-lambda-and-private-rds.md)) |
| .NET 9 | Hết hỗ trợ 10/11/2026; Lambda chỉ có runtime dotnet8/dotnet10 | Nâng lên .NET 10 LTS (27/11) |
| Loader chạy 1 process | Athena/STS là API public, RDS nằm trong VPC không NAT | Tách export (ngoài VPC → S3) và load (trong VPC ← S3) |
| Redis/ElastiCache trên cloud | ~$12/tháng cho một site ít truy cập | Cache trong bộ nhớ từng instance, key theo run đã load |
| Domain riêng | Chưa mua | Dùng `*.cloudfront.net`; domain + ACM thêm sau |
| Titan Text Embeddings V2 (S3) | Bedrock không có model này ở ap-southeast-1 | Cohere Embed Multilingual v3, 1024 chiều, hiểu CV tiếng Việt ([ADR 003](docs/adr/003-hybrid-search.md)) |
| Claude Haiku tách skill từ CV (S3) | Tốn token, chậm, kết quả không ổn định, vẫn phải map về 83 tên | Pipeline publish regex (`skill_dictionary`), Radar chạy đúng regex đó trên CV |
| API gọi Bedrock trực tiếp (S3) | API nằm trong VPC không NAT; endpoint ~$9–10/tháng | Lambda `cv` ngoài VPC, gọi `api` bằng `lambda:Invoke` ([ADR 004](docs/adr/004-cv-function-outside-the-vpc.md)) |
| Cache kết quả CV trong Redis 24h (S3) | Không có Redis trên cloud | Bộ nhớ từng instance, 30 phút, key là SHA-256 của file |
| Embed hết job trong một lần (S3) | Quota 300.000 token/phút, cần ~4,15 triệu token | Export đi theo nhịp, tối đa 7 phút, job kỹ thuật trước, lần sau làm tiếp |

---

## 0. Tech stack chốt

| Lớp | Công nghệ | Ghi chú |
|---|---|---|
| Backend | ASP.NET Core 9 Web API (Minimal API) | *API chính* |
| ORM | EF Core 9 + Npgsql + `Pgvector.EntityFrameworkCore` | *map bảng + vector* |
| DB | PostgreSQL 16 + pgvector (local: Docker, cloud: RDS) | |
| Cache / rate limit | Redis (local: Docker, cloud: ElastiCache hoặc Upstash free) | |
| AI | Amazon Bedrock — Titan Embeddings v2 + Claude Haiku / Nova Lite | *embedding + tách skill* |
| Frontend | Blazor WebAssembly (toàn C#) | *host tĩnh trên S3 + CloudFront* |
| Hosting API | AWS App Runner (container) | *đơn giản hơn ECS* |
| Observability | OpenTelemetry → CloudWatch / Aspire Dashboard local | |
| CI/CD | GitHub Actions | |

## 1. Cấu trúc repo

```
job-market-radar/
├─ src/
│  ├─ Radar.Api/              # ASP.NET Core API (Endpoints/, Services/)
│  ├─ Radar.Domain/           # Entities: Job, Skill, JobSkill, TrendSnapshot, RoleDemand, LoadRun
│  ├─ Radar.Infrastructure/   # DbContext, Migrations
│  ├─ Radar.Loader/           # Console app: Gold (marker + Athena) → Postgres
│  └─ Radar.Web/              # Blazor WASM (Sprint 2)
├─ tests/Radar.Tests/         # xUnit + Testcontainers + WebApplicationFactory
├─ infra/docker-compose.yml
├─ scripts/gold-env.ps1       # lấy cấu hình Gold từ Terraform output của repo pipeline
├─ .github/workflows/ci.yml
└─ PLAN.md
```

---

## Sprint 1 (30/11 – 06/12): Dữ liệu vào DB + API Trends

**Sprint Goal:** Gọi `GET /api/trends` ở local trả về top skill & lương thật từ dữ liệu P2.

| P | Task | Est | Trạng thái |
|---|---|---|---|
| P0 | 1.1 Setup solution + docker-compose | 2h | Code xong |
| P0 | 1.2 Thiết kế schema + EF migrations | 3h | Code xong (migration `Init`) |
| P0 | 1.3 Radar.Loader: Gold → Postgres | 4h | Xong; load thật 9.047 job (27/11) |
| P0 | 1.4 Bảng `trend_snapshots` | 2h | Xong (theo ngày, từ `skill_demand`) |
| P0 | 1.5 Endpoints `/api/trends`, `/api/jobs` | 3h | Xong (+ `/api/trends/salary`, `/api/roles`, `/health`) |
| P1 | 1.6 Redis cache cho trends | 1h | Xong; hit 6–8 ms median ([benchmark](docs/benchmark.md)) |
| P2 | 1.7 Integration test với Testcontainers | 2h | Xong; 8/8 pass, phát hiện 2 lỗi 500 đã sửa |

### Checklist Sprint 1 (27/11)
- [x] `docker compose -f infra/docker-compose.yml up -d` chạy OK (`RADAR_DB_PORT=5433` khi máy đã có Postgres ở 5432)
- [x] `dotnet test`: 42/42 pass (34 unit + 8 integration)
- [x] Loader load thật 2 lần liên tiếp → lần 2 bỏ qua, số dòng `jobs` không đổi (lần 2 nay chỉ 8,7 s, không gọi Athena)
- [x] `--force` → 9.047 "unchanged"
- [x] Top 20 skill ngày gần nhất: SQL 0,24 ms; API cache hit 6,6 ms median (ghi `docs/benchmark.md`)
- [x] Scalar mở được ở `/scalar/v1` (Development)
- [x] CI trên GitHub xanh (commit `3d0fccc`, gồm 8 integration test)

### Phát hiện khi load thật, chưa sửa
- Level `Lead` gồm cả "Product Manager", "Sales Manager"...: 2.442/2.796 tin `Lead` không thuộc role kỹ thuật nào.
  Lương theo level khi không lọc role vì thế lẫn quản lý ngoài kỹ thuật. Hướng sửa: chỉ coi "Manager" là `Lead` khi
  title có từ kỹ thuật (engineering, data, software...), làm đầu Sprint 2.

**Definition of Done S1:** code merge vào `main`, `README` có hướng dẫn chạy local, demo được 3 endpoint.

---

## Sprint 2 (07/12 – 13/12): Frontend + Deploy public

**Sprint Goal:** Có link public (domain riêng) hiển thị dashboard thị trường.

| P | Task | Est | Phụ thuộc |
|---|---|---|---|
| P0 | 2.1 Blazor WASM: trang Dashboard | 5h | S1 |
| P0 | 2.2 Dockerfile API + App Runner | 3h | S1 |
| P0 | 2.3 RDS Postgres (free tier) + chạy migration | 2h | — |
| P0 | 2.4 S3 + CloudFront cho frontend, domain + HTTPS | 2h | 2.1 |
| P1 | 2.5 GitHub Actions: build, test, deploy | 3h | 2.2 |
| P2 | 2.6 Landing page song ngữ VI/EN | 2h | 2.1 |
| | **Tổng** | **17h** (P0+P1 = 15h) | |

> Thực hiện 27–28/11, sớm hơn lịch. Hạ tầng đổi sang Lambda + RDS private (xem bảng điều chỉnh và ADR 002).

### 2.1 Dashboard
- Biểu đồ: top skill (bảng xếp hạng có thanh), xu hướng tuần (line), lương theo level (khoảng p25–p75 + median,
  kèm tỷ lệ phủ). Tự vẽ SVG thay cho `ApexCharts.Blazor` (không JS interop, bundle nhỏ)
- Bộ lọc: role (trang trends); role, remote, level, skill, từ khoá (trang jobs), lưu trong URL
- [x] Có loading state & empty state (tuần mới có 1 điểm → câu giải thích thay biểu đồ)
- [x] Responsive trên mobile (kiểm tra ở 390 px)

### 2.2 Deploy API
- API chạy trên Lambda (`AddAWSLambdaHosting`), function URL chỉ CloudFront gọi được (OAC)
- Không có connection string bí mật: API đăng nhập RDS bằng IAM token, role `radar_api` chỉ SELECT
- Health check `GET /health`
- [x] `curl https://<dist>.cloudfront.net/health` → 200 (92–129 ms khi warm)

### 2.3 RDS
- `db.t4g.micro` PostgreSQL 16, subnet private, không NAT; `vector` do migration tạo
- Security group chỉ cho các Lambda trong VPC
- [x] Loader chạy được vào RDS (export 14,5 s, load 33,7 s; 8.736 job, 28/11)

### 2.4 Frontend hosting
- `dotnet publish` → sync lên S3 private, CloudFront (domain mặc định, HTTPS sẵn)
- Không cần CORS: site và API cùng một địa chỉ
- [x] Mở `https://d180f3m2fqs90s.cloudfront.net` thấy dashboard có dữ liệu thật

### 2.5 CI/CD
- `ci.yml`: PR → build + test + terraform validate + Checkov; push `main` → package, cập nhật 3 Lambda, sync S3,
  invalidate CloudFront
- Dùng **OIDC** GitHub → AWS (*không lưu access key*); Terraform apply vẫn làm tay
- [x] Merge PR → site tự cập nhật (cần 3 secret trong GitHub): run 46150874650 (28/11) cập nhật 3 Lambda,
  sync S3, invalidate CloudFront. Hai lỗi gặp trước đó: OIDC `sub` của GitHub có ID số
  (`owner@id/repo@id`) nên trust policy phải theo dạng này; pwsh trên Linux mở rộng `"*"` khi truyền qua `@args`

**DoD S2:** link public chạy, gửi cho 3 bạn trong chương trình dùng thử, ghi feedback vào `docs/feedback.md`.

---

## Sprint 3 (14/12 – 20/12): CV Matcher (tính năng "wow")

**Sprint Goal:** Upload CV PDF → nhận top 10 job phù hợp + danh sách skill còn thiếu, trong < 10s.

| P | Task | Est | Phụ thuộc |
|---|---|---|---|
| P0 | 3.1 Bật Bedrock + BedrockClient (embedding, chat) | 2h | — |
| P0 | 3.2 Backfill embedding cho jobs | 2h | 3.1 |
| P0 | 3.3 `POST /api/cv/match`: PDF → text → skills | 4h | 3.1 |
| P0 | 3.4 Hybrid search (BM25 + vector, RRF) | 3h | 3.2 |
| P0 | 3.5 Skill gap + trang CV Matcher UI | 3h | 3.3, 3.4 |
| P1 | 3.6 Stream tiến trình bằng SSE | 2h | 3.5 |
| | **Tổng** | **16h** (P0 = 14h) | |

### 3.1 Bedrock
- Model: `cohere.embed-multilingual-v3` ở `ap-southeast-1` (cần chấp nhận thoả thuận Marketplace một lần cho tài khoản)
- Package: `AWSSDK.BedrockRuntime`, `InvokeModel`, 96 văn bản mỗi lần; client ở `src/Radar.Infrastructure/Embeddings.cs`
- [x] Gọi thật, ghi latency vào `docs/benchmark.md` (30/11)

### 3.2 Backfill
- Export embed job có nội dung mới (so hash), load ghi `embedding` + `embedding_hash`; cache vector trên S3
- [x] Chi phí ước tính trong `docs/cost.md`
- [ ] 100% job active có embedding trên AWS

### 3.3 CV endpoint
- Nhận thẳng PDF (`application/pdf`), giới hạn 2MB và 10 trang; trích text bằng `PdfPig`
- Skill: chạy regex của `skill_dictionary` trên text CV (khớp pipeline 1.000/1.000 tin mẫu, 29/11)
- **Không lưu file CV**; kết quả giữ trong bộ nhớ 30 phút theo SHA-256 (*CV trùng không gọi AI lần 2*)
- Giới hạn 10 lượt/phút mỗi instance; trần 200 lượt/ngày cho mọi instance bằng DynamoDB (làm sớm từ 4.2, vì trang công khai)
- Thông báo quyền riêng tư: CV được gửi qua Bedrock để phân tích, không lưu (Nghị định 13/2023)
- [x] CV mẫu (tạo trong test, không dùng CV thật) trả skill hợp lý
- [x] Đọc cấp bậc, số năm, chức danh, quốc gia; đo trên 46 CV giả ([cv-reading](docs/cv-reading.md)). Chỉ cấp bậc và quốc gia dùng để xếp hạng

### 3.4 Hybrid search
```sql
-- vector: 50 job gần nhất theo ngữ nghĩa
SELECT id, row_number() OVER (ORDER BY embedding <=> @q) AS r FROM jobs WHERE is_active ORDER BY embedding <=> @q LIMIT 50;
-- keyword: 50 job khớp từ khoá nhất (search_vector đã có sẵn từ Sprint 1)
SELECT id, row_number() OVER (ORDER BY ts_rank(search_vector, websearch_to_tsquery('english', @kw)) DESC) AS r
FROM jobs WHERE is_active AND search_vector @@ websearch_to_tsquery('english', @kw) LIMIT 50;
```
- Gộp bằng **Reciprocal Rank Fusion**: `score = Σ 1/(60 + rank)` (*trộn 2 bảng xếp hạng*)
- [x] So full-text với xếp theo skill trùng cho nhánh từ khoá → giữ full-text (ADR 003)
- [ ] So sánh 5 CV: vector-only vs hybrid bằng embedding thật → ghi nhận xét vào `docs/adr/003-hybrid-search.md`

### 3.5 Skill gap
- Với top 10 job: đếm skill yêu cầu (bảng `job_skills`) mà CV chưa có → "Thiếu Docker (7/10 job), Kafka (4/10)"
- UI: kéo-thả PDF, thanh tiến trình, card job + badge skill thiếu
- [ ] End-to-end < 10s trên link public

**DoD S3:** demo video 1 phút (upload CV → kết quả), đăng lên README.

---

## Sprint 4 (21/12 – 27/12): Production-ready + số liệu

**Sprint Goal:** Hệ thống chịu được spam & tải, có số liệu thật để viết bài System Design.

| P | Task | Est | Phụ thuộc |
|---|---|---|---|
| P0 | 4.1 Rate limiting (IP) bằng Redis | 2h | — |
| P0 | 4.2 Budget guard + AWS Budgets alarm | 2h | — |
| P0 | 4.3 OpenTelemetry: trace HTTP → DB → Bedrock | 3h | — |
| P0 | 4.4 Load test k6 + ghi kết quả | 3h | 4.1 |
| P1 | 4.5 Lịch chạy Loader hàng ngày (EventBridge, sau khi pipeline publish) | 2h | — |
| P1 | 4.6 Bài viết System Design (#15) | 3h | 4.4 |
| | **Tổng** | **15h** | |

### 4.1 Rate limit
- `/api/cv/match`: **5 lần/IP/ngày**; `/api/trends`: 60 req/phút
- Redis sliding window (dùng chung khi App Runner scale nhiều instance); trả `429` + header `Retry-After`
- Khi Redis lỗi: **fail-closed** cho CV (chặn), **fail-open** cho trends (cho qua) → ghi ADR
- [ ] Test: lần gọi thứ 6 nhận 429

### 4.2 Budget guard
- Đã làm ở S3: đếm lượt CV theo ngày trong DynamoDB (không có Redis trên cloud), vượt 200 lượt → 429 kèm thông báo
- AWS Budgets: email cảnh báo ở $10 và $20
- [ ] Giả lập vượt ngưỡng → UI hiện "Hết lượt hôm nay"

### 4.3 Tracing
- `OpenTelemetry.Extensions.Hosting` + instrumentation ASP.NET Core, Npgsql, HttpClient; span thủ công cho Bedrock (ghi model, token, latency)
- Local: .NET Aspire Dashboard; cloud: CloudWatch / X-Ray
- [ ] Xem được 1 trace đầy đủ cho 1 lượt CV match

### 4.4 Load test
```js
// tests/load/trends.js — chạy: k6 run tests/load/trends.js
import http from 'k6/http';
export const options = { stages: [{ duration: '1m', target: 200 }, { duration: '2m', target: 500 }] };
export default () => http.get('https://api.<domain>/api/trends?role=backend');
```
- Ghi: RPS, p50/p95/p99, % lỗi, CPU/RAM App Runner, điểm bắt đầu gục
- [ ] `docs/benchmark.md` có bảng số liệu + nhận xét

### 4.6 Bài viết
- Sơ đồ kiến trúc, 3 ADR (hybrid search, rate-limit fail mode, App Runner vs ECS), benchmark, chi phí/tháng, **chi phí cho mỗi lượt CV match**
- Đăng LinkedIn/Viblo + gắn vào README

---

## Rủi ro

| Rủi ro | Ảnh hưởng | Cách xử lý |
|---|---|---|
| Lương chỉ có ở ~38% tin, chủ yếu big tech Mỹ | Dashboard lương lệch | Luôn hiện tỷ lệ phủ + ghi chú "không phải mặt bằng thị trường" |
| Chưa được cấp quyền dùng model Bedrock | Trễ S3 | Request access ngay **ngày 1 S1** |
| Chi phí AWS vượt credit | Phải tắt site | Budgets alarm, free tier, App Runner pause khi không demo |
| Bị spam CV | Đốt tiền | Rate limit + budget guard (làm S4, nhưng có thể kéo lên S3) |
| Gold đổi schema | Loader hỏng | Loader kiểm tra marker đủ 4 bảng; test contract trong `GoldRowTests` |
| Ổ đĩa máy dev gần đầy | Không chạy được Docker/NuGet | NuGet cache ở `D:\tools\nuget`; dọn ổ C trước khi kéo image |
| Lịch FCJ/khóa luận dồn | Trễ sprint | Cắt P1/P2 trước, giữ P0 |

## Definition of Done (chung)
- [ ] Code ở `main`, CI xanh
- [ ] Có ít nhất 1 test cho logic mới
- [ ] README / docs cập nhật
- [ ] Chạy được trên link public (từ S2 trở đi)
- [ ] Không có secret trong repo (account ID chỉ nằm trong biến môi trường)

## Mốc thời gian

| Ngày | Sự kiện |
|---|---|
| 30/11 | Bắt đầu S1 · **request Bedrock access** |
| 06/12 | Demo S1 (local) + tự retro 15 phút |
| 13/12 | Link public đầu tiên |
| 20/12 | CV Matcher live + video demo |
| 27/12 | Benchmark + bài System Design · Retro tổng |

## Retro mỗi tuần (ghi vào `docs/retro.md`)
- Làm được gì / không kịp gì, vì sao?
- Ước lượng lệch bao nhiêu giờ? → chỉnh capacity sprint sau
