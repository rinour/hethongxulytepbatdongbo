# Giới thiệu

Họ tên: Đặng Quang Tuệ
Mã SV: DTC245200193
Lớp CNTT K23A
Đề tài 5 Hệ thống xử lý tệp bất đồng bộ

# Hệ thống Xử lý Tệp Bất đồng bộ (Đề tài 05)

Dự án bài tập lớn học phần **Phát triển ứng dụng phân tán** — xây dựng trên **.NET 10**, **ASP.NET Core Minimal API**, **RabbitMQ**, **PostgreSQL** và **Docker Compose**.

Hệ thống cho phép người dùng tải tệp lên, tạo yêu cầu xử lý bất đồng bộ (nén ZIP, tạo thumbnail, chuyển đổi văn bản, phân tích metadata/checksum), đưa job vào hàng đợi RabbitMQ, xử lý nền bởi các Worker độc lập, theo dõi trạng thái theo thời gian thực và tải về tệp kết quả.

---

## 1. Kiến trúc hệ thống

```text
Web Client (BFF + UI :8080)
        |
        v
  File API (:5000)  ───────> RabbitMQ (:5672 / UI :15672) ───────> Processing Worker (xN)
        |                           |                                    |
        +────────────> PostgreSQL (:5432) <──────────────────────────────+
        |                                                                |
        +────────────> Shared File Storage (Docker Volume) <─────────────+
```

```mermaid
flowchart LR
    U[Trình duyệt] --> C[Web Client / BFF<br/>:8080]
    C -->|HTTP REST| A[File API<br/>Minimal API :5000]
    A -->|Publish + Confirms| MQ[(RabbitMQ<br/>file.processing.jobs)]
    MQ -->|Consume prefetch=1| W[Processing Worker<br/>x1..N]
    MQ -.->|Retry TTL 5s| R[(file.processing.retry)]
    R -.-> MQ
    W -.->|Exhausted / Invalid| DLQ[(file.processing.dlq)]
    A <-->|EF Core| DB[(PostgreSQL)]
    W <-->|EF Core| DB
    A <-->|Read/Write| FS[(File Storage Volume)]
    W <-->|Read/Write| FS
```

### Các thành phần trong solution

| Thành phần                               | Vai trò                                                                                                                                                                  |
| ---------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `src/AsyncFileProcessing.Contracts`      | Hợp đồng dùng chung: enums (`JobStatus`, `ProcessingOperation`), DTOs, RabbitMQ message models, constants (`X-Correlation-ID`).                                          |
| `src/AsyncFileProcessing.Infrastructure` | EF Core (`AppDbContext`, PostgreSQL + tùy chọn SQLite), retry khởi tạo DB, `LocalFileStorage` (chống path traversal), `RabbitMqConnectionProvider` & `RabbitMqTopology`. |
| `src/AsyncFileProcessing.Api`            | ASP.NET Core Minimal API: nhận tệp, tạo job, gửi message với Publisher Confirms, outbox tự gửi lại khi RabbitMQ phục hồi, health checks, OpenAPI.                        |
| `src/AsyncFileProcessing.Worker`         | Background Worker tiêu thụ RabbitMQ (`AsyncEventingBasicConsumer`), idempotent consumer, retry & DLQ, 4 bộ xử lý tệp thực tế.                                            |
| `src/AsyncFileProcessing.Client`         | Web App (ASP.NET Core + static dashboard tiếng Việt) kiêm BFF proxy gọi `file-api` qua mạng Docker nội bộ.                                                               |
| `tests/AsyncFileProcessing.Tests`        | Unit tests (xUnit) kiểm thử 4 processor và bảo vệ path traversal của storage.                                                                                            |

---

## 2. Chức năng chính & mở rộng đã hoàn thiện

### Chức năng bắt buộc

- Tải lên/đăng ký tệp (`POST /files`).
- Tạo job xử lý với trạng thái ban đầu `Pending` (`POST /jobs`).
- Đưa job vào RabbitMQ (exchange & queue durable, persistent message, Publisher Confirms).
- Worker nhận job và xử lý 4 thao tác thực tế:
  - `Compress`: nén tệp thành `.zip` (`System.IO.Compression`).
  - `Thumbnail`: tạo ảnh thu nhỏ PNG thực sự cho ảnh (`SkiaSharp`) hoặc thẻ preview `.svg` cho tệp khác (PDF, TXT, CSV...).
  - `Convert`: chuyển đổi tệp văn bản UTF-8 (`uppercase`, `lowercase`, `json`).
  - `Analyze`: phân tích metadata (SHA-256, MD5, kích thước, số dòng/từ hoặc độ phân giải ảnh) xuất ra báo cáo `.json`.
- Cập nhật vòng đời trạng thái `Pending` → `Processing` → `Completed` / `Failed`.
- Lưu đường dẫn và metadata kết quả trong DB & tệp kết quả trên shared volume.
- Tra cứu danh sách/chi tiết job (`GET /jobs`, `GET /jobs/{id}`) và tải tệp kết quả (`GET /files/{id}/result`).

### Tính năng mở rộng & khả năng chịu lỗi (Fault Tolerance)

- **Retry & Dead-Letter Queue (DLQ)**: Lỗi tạm thời tự đẩy qua `file.processing.retry` (TTL `5000ms`, tối đa `3` lần thử). Lỗi không thể thử lại hoặc vượt số lần thử sẽ đánh dấu `Failed` và chuyển envelope lỗi vào `file.processing.dlq`.
- **Idempotent Consumer**: Nếu nhận lại message của job đã `Completed`, Worker bỏ qua an toàn và `ACK`.
- **Outbox tự phục hồi khi RabbitMQ tạm dừng**: Nếu RabbitMQ ngưng hoạt động khi gọi `POST /jobs`, job vẫn được lưu ở DB với `PublishedToQueue = false` (`Pending`); `PendingJobOutboxService` tự động gửi lại khi RabbitMQ hoạt động trở lại.
- **Correlation ID**: Truyền `X-Correlation-ID` xuyên suốt Client → API → RabbitMQ header/payload → Worker → Database → Logging.
- **Health Check**: `/health/live` và `/health/ready` trên API & Worker; `/health` trên Web Client.
- **Structured Logging**: Ghi log định dạng JSON (`Logging__UseJson=true` trong Docker) kèm scope `CorrelationId`, `JobId`, `FileId`, `Operation`, `Attempt`.
- **Mở rộng ngang (Horizontal Scaling)**: Worker dùng `prefetchCount=1`, có thể chạy nhiều bản sao song song.

---

## 3. Danh sách API

### API tối thiểu theo đề bài

| Method | Endpoint             | Mô tả                                                                       |
| ------ | -------------------- | --------------------------------------------------------------------------- |
| `POST` | `/files`             | Tải tệp lên (`multipart/form-data`, trường `file`, tùy chọn `description`). |
| `POST` | `/jobs`              | Tạo job xử lý (`{ fileId, operation, options }`).                           |
| `GET`  | `/jobs/{id}`         | Tra cứu trạng thái & chi tiết job.                                          |
| `GET`  | `/jobs`              | Liệt kê jobs (hỗ trợ `?status=`, `?fileId=`, `?operation=`, `?limit=`).     |
| `GET`  | `/files/{id}/result` | Tải tệp kết quả đã xử lý (mới nhất hoặc theo `?jobId=`).                    |

### API bổ trợ

| Method | Endpoint                        | Mô tả                                                 |
| ------ | ------------------------------- | ----------------------------------------------------- |
| `GET`  | `/files`                        | Danh sách tệp đã tải lên.                             |
| `GET`  | `/files/{id}`                   | Chi tiết tệp và lịch sử job.                          |
| `GET`  | `/files/{id}/download`          | Tải lại tệp gốc.                                      |
| `GET`  | `/jobs/{id}/result`             | Tải kết quả của một job cụ thể.                       |
| `POST` | `/jobs/{id}/retry`              | Thủ công gửi lại job `Failed` hoặc chưa được publish. |
| `GET`  | `/stats`                        | Thống kê số lượng tệp & job theo trạng thái.          |
| `GET`  | `/health/live`, `/health/ready` | Kiểm tra sức khỏe dịch vụ.                            |
| `GET`  | `/openapi/v1.json`              | Tài liệu OpenAPI schema.                              |

---

## 4. Biến môi trường cấu hình

Sao chép `.env.example` thành `.env` nếu muốn tùy chỉnh cổng hoặc mật khẩu:

| Biến                       | Mặc định         | Ý nghĩa                             |
| -------------------------- | ---------------- | ----------------------------------- |
| `POSTGRES_DB`              | `fileprocessing` | Tên database PostgreSQL             |
| `POSTGRES_USER`            | `postgres`       | Tài khoản PostgreSQL                |
| `POSTGRES_PASSWORD`        | `postgres`       | Mật khẩu PostgreSQL                 |
| `POSTGRES_PORT`            | `5432`           | Cổng PostgreSQL trên máy host       |
| `RABBITMQ_DEFAULT_USER`    | `guest`          | Tài khoản RabbitMQ                  |
| `RABBITMQ_DEFAULT_PASS`    | `guest`          | Mật khẩu RabbitMQ                   |
| `RABBITMQ_PORT`            | `5672`           | Cổng AMQP RabbitMQ                  |
| `RABBITMQ_MANAGEMENT_PORT` | `15672`          | Cổng giao diện quản trị RabbitMQ    |
| `RABBITMQ_MAX_RETRIES`     | `3`              | Số lần thử tối đa trước khi vào DLQ |
| `RABBITMQ_RETRY_DELAY_MS`  | `5000`           | Độ trễ retry (ms)                   |
| `FILE_API_PORT`            | `5000`           | Cổng File API trên host             |
| `MAX_FILE_SIZE_BYTES`      | `52428800`       | Dung lượng tệp tối đa (50 MB)       |
| `WEB_CLIENT_PORT`          | `8080`           | Cổng Web Client trên host           |

---

## 5. Hướng dẫn cài đặt và chạy

### Cách 1: Chạy toàn bộ bằng Docker Compose (Khuyến nghị)

Yêu cầu: Docker Desktop / Docker Engine đã khởi động.

```powershell
# (Tùy chọn) Tạo file cấu hình .env từ mẫu
Copy-Item .env.example .env

# Build và khởi chạy toàn bộ hệ thống
docker compose up --build -d

# Kiểm tra trạng thái container
docker compose ps
```

Mở trình duyệt:

- **Web Client (Dashboard):** http://localhost:8080
- **File API:** http://localhost:5000 (OpenAPI: http://localhost:5000/openapi/v1.json)
- **RabbitMQ Management UI:** http://localhost:15672 (`guest` / `guest`)

Mở rộng số lượng Processing Worker:

```powershell
docker compose up -d --scale processing-worker=3
```

Xem log theo luồng xử lý:

```powershell
docker compose logs -f file-api processing-worker
```

Dừng hệ thống:

```powershell
docker compose down          # Giữ nguyên dữ liệu
docker compose down -v       # Xóa cả volume DB/RabbitMQ/Storage
```

### Cách 2: Chạy Unit Tests và Build bằng .NET 10 SDK

```powershell
dotnet restore AsyncFileProcessing.slnx
dotnet build AsyncFileProcessing.slnx --no-restore
dotnet test AsyncFileProcessing.slnx --no-build
```

---

## 6. Kiểm thử nhanh bằng `curl`

```bash
# 1. Tạo file mẫu và upload
echo "Xin chao he thong phan tan" > sample.txt
curl -s -X POST http://localhost:5000/files \
  -H "X-Correlation-ID: demo-001" \
  -F "file=@sample.txt" \
  -F "description=Tệp thử nghiệm"

# 2. Tạo job nén ZIP (thay <FILE_ID> bằng id trả về ở bước 1)
curl -s -X POST http://localhost:5000/jobs \
  -H "Content-Type: application/json" \
  -H "X-Correlation-ID: demo-001" \
  -d '{"fileId":"<FILE_ID>","operation":"Compress"}'

# 3. Kiểm tra trạng thái job (thay <JOB_ID>)
curl -s http://localhost:5000/jobs/<JOB_ID>

# 4. Danh sách tất cả job
curl -s http://localhost:5000/jobs

# 5. Tải kết quả đã xử lý
curl -L -o result.zip http://localhost:5000/files/<FILE_ID>/result
```

---

## 7. Kịch bản minh họa khả năng chịu lỗi (demo khi bảo vệ)

1. **Tạm dừng Worker:**
   - `docker compose stop processing-worker`
   - Tải tệp & tạo job trên Web Client → Job vẫn được nhận, trạng thái `Pending` nằm bền vững trong RabbitMQ.
   - `docker compose start processing-worker` → Worker tự kết nối lại và xử lý hết các job tồn đọng thành `Completed`.
2. **Tạm dừng RabbitMQ:**
   - `docker compose stop rabbitmq`
   - Tạo job mới → API không crash, lưu job vào DB (`Pending`, ghi chú _Đợi RabbitMQ…_).
   - `docker compose start rabbitmq` → `PendingJobOutboxService` tự gửi lại job vào hàng đợi, Worker nhận và hoàn tất.
3. **Thử DLQ (lỗi không thể thử lại):**
   - Upload một tệp nhị phân (ví dụ ảnh `.png`) và tạo job `Convert` → Worker phát hiện tệp nhị phân, đánh dấu `Failed` và chuyển bản tin lỗi sang hàng đợi `file.processing.dlq` (xem trực tiếp trong RabbitMQ Management UI).

Xem thêm mô tả chi tiết luồng giao tiếp tại [docs/architecture.md](docs/architecture.md).
