# Kiến trúc & Luồng xử lý chi tiết

Tài liệu tham khảo nhanh để đưa vào quyển báo cáo bài tập lớn (Đề tài 05 - Hệ thống xử lý tệp bất đồng bộ).

## 1. Sơ đồ tuần tự (Sequence Diagram)

```mermaid
sequenceDiagram
    autonumber
    actor User as Người dùng
    participant Web as Web Client (BFF)
    participant API as File API
    participant DB as PostgreSQL
    participant FS as File Storage
    participant MQ as RabbitMQ
    participant W as Processing Worker

    User->>Web: Chọn tệp & tải lên
    Web->>API: POST /files (X-Correlation-ID)
    API->>FS: Lưu tệp gốc (uploads/{fileId}_{name})
    API->>DB: INSERT files
    API-->>Web: 201 Created (FileDto)

    User->>Web: Chọn thao tác & tạo job
    Web->>API: POST /jobs (X-Correlation-ID)
    API->>DB: INSERT jobs (Status=Pending, PublishedToQueue=false)
    API->>MQ: BasicPublishAsync (exchange=file.processing.exchange, persistent, confirms)
    API->>DB: UPDATE jobs (PublishedToQueue=true)
    API-->>Web: 202 Accepted (JobDto)

    MQ-->>W: Deliver message (prefetch=1)
    W->>DB: SELECT job (kiểm tra idempotency)
    W->>DB: UPDATE Status=Processing, AttemptCount++
    W->>FS: Đọc tệp gốc
    W->>W: Thực thi Processor (Compress/Thumbnail/Convert/Analyze)
    W->>FS: Lưu tệp kết quả (results/{fileId}/{jobId}_{name})
    W->>DB: UPDATE Status=Completed, ResultPath, ResultMetadataJson
    W-->>MQ: BasicAckAsync

    User->>Web: Tải kết quả
    Web->>API: GET /files/{id}/result
    API->>DB: SELECT completed job
    API->>FS: Đọc tệp kết quả
    API-->>Web: Stream tệp kết quả
```

## 2. Cơ chế Retry & Dead-Letter Queue (DLQ)

```mermaid
flowchart TD
    Main["file.processing.jobs<br/>(Main Queue)"] --> Worker["Processing Worker"]
    Worker -->|Thành công| Done["DB: Completed + ACK"]
    Worker -->|Lỗi tạm thời & Attempt < MaxRetries| RetryEx["file.processing.retry.exchange"]
    RetryEx --> RetryQ["file.processing.retry<br/>(TTL = 5000ms)"]
    RetryQ -->|Hết TTL| MainEx["file.processing.exchange"]
    MainEx --> Main
    Worker -->|Lỗi không thể thử lại hoặc Attempt >= MaxRetries| Failed["DB: Failed + ACK"]
    Failed --> DLX["file.processing.dlx"]
    DLX --> DLQ["file.processing.dlq"]
```

## 3. Lược đồ cơ sở dữ liệu

### Bảng `files`
- `Id` (`uuid`, PK)
- `OriginalFileName` (`varchar(512)`)
- `StoredPath` (`varchar(1024)`)
- `ContentType` (`varchar(256)`)
- `SizeBytes` (`bigint`)
- `Description` (`varchar(1024)`, nullable)
- `CorrelationId` (`varchar(128)`)
- `UploadedAt` (`timestamptz`)

### Bảng `jobs`
- `Id` (`uuid`, PK)
- `FileId` (`uuid`, FK → `files.Id`, ON DELETE CASCADE)
- `Operation` (`varchar(64)`): `Compress`, `Thumbnail`, `Convert`, `Analyze`
- `Status` (`varchar(64)`): `Pending`, `Processing`, `Completed`, `Failed`
- `OptionsJson` (`text`, nullable)
- `PublishedToQueue` (`boolean`)
- `AttemptCount` (`int`)
- `MaxRetries` (`int`)
- `CorrelationId` (`varchar(128)`)
- `ResultPath`, `ResultFileName`, `ResultContentType`, `ResultSizeBytes`, `ResultMetadataJson`
- `ErrorMessage` (`varchar(2048)`, nullable)
- `CreatedAt`, `StartedAt`, `CompletedAt`, `UpdatedAt` (`timestamptz`)
