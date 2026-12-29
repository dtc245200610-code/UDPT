# Kiến trúc & Luồng giao tiếp — Hệ thống Giám sát Cảm biến IoT

Tài liệu mô tả chi tiết kiến trúc phân tán, sơ đồ tuần tự giao tiếp, mô hình dữ liệu và các kịch bản phục hồi lỗi cho **Đề tài 06**.

## 1. Sơ đồ kiến trúc tổng quan

```mermaid
flowchart LR
    Sim["SensorSimulator (Console App)"] -->|REST POST /sensors, /readings| Api["SensorApi (.NET 10 Minimal API)"]
    Api -->|Publish reading.received| Rmq["RabbitMQ (iot.events / iot.dlx)"]
    Rmq -->|Consume sensor.readings| Worker["MonitorWorker (.NET Worker)"]
    Worker -->|Save reading + check threshold| Pg[("PostgreSQL Database")]
    Api -->|Query sensors, history, stats| Pg
    Worker -->|Publish reading.processed & alert.triggered| Rmq
    Rmq -->|Consume notification.*| Notif["NotificationService (SignalR Hub)"]
    Rmq -->|Consume audit.alerts| Audit["AuditService (Audit & Summary)"]
    Notif -->|SignalR WebSocket /hubs/alerts| Dash["DashboardWeb (Web Client)"]
    Dash -->|REST Proxy /api/*| Api
    Dash -->|REST Proxy /api/audit/*| Audit
```

## 2. Sơ đồ tuần tự (End-to-End & Cảnh báo Realtime)

```mermaid
sequenceDiagram
    participant S as SensorSimulator
    participant A as SensorApi
    participant Q as RabbitMQ
    participant W as MonitorWorker
    participant D as PostgreSQL
    participant N as NotificationService
    participant U as AuditService
    participant C as DashboardWeb

    S->>A: POST /sensors/{id}/readings (X-Correlation-Id)
    A->>D: Kiểm tra sensor tồn tại
    A->>Q: Publish SensorReadingReceivedEvent (iot.events)
    A-->>S: 202 Accepted (Queued)

    Q->>W: Deliver message (sensor.readings)
    W->>D: Kiểm tra idempotency theo ReadingId
    W->>W: ThresholdEvaluator.Evaluate(value, threshold)
    W->>D: Lưu SensorReadingEntity (Normal / Alert)
    W->>Q: Publish SensorReadingProcessedEvent
    opt Value > AlertThreshold
        W->>Q: Publish SensorAlertTriggeredEvent
    end
    W-->>Q: BasicAck

    Q->>N: Deliver notification.readings / notification.alerts
    N-->>C: SignalR SendAsync("ReadingUpdated" / "AlertTriggered")
    Q->>U: Deliver audit.alerts
    U->>U: Ghi alerts.jsonl & cập nhật summary
```

## 3. Mô hình dữ liệu (PostgreSQL)

```mermaid
erDiagram
    SENSORS ||--o{ SENSOR_READINGS : has
    SENSORS {
        varchar id PK
        varchar name
        varchar type
        varchar unit
        varchar location
        double alert_threshold
        timestamptz created_at
        timestamptz updated_at
    }
    SENSOR_READINGS {
        uuid id PK
        varchar sensor_id FK
        timestamptz measured_at
        double value
        double alert_threshold
        varchar alert_status
        boolean is_alert
        varchar correlation_id
        timestamptz processed_at
    }
```

## 4. RabbitMQ Topology

| Thành phần | Tên | Kiểu / Vai trò |
|---|---|---|
| Main Exchange | `iot.events` | `topic`, durable — điều phối mọi sự kiện cảm biến & cảnh báo |
| Dead-Letter Exchange | `iot.dlx` | `direct`, durable — nhận message lỗi hoặc vượt quá số lần retry |
| Queue xử lý chính | `sensor.readings` | Durable, gắn `x-dead-letter-exchange: iot.dlx` (`sensor.reading.received`) |
| Dead-Letter Queue | `sensor.readings.dlq` | Durable — lưu message JSON hỏng, sensor không tồn tại, hoặc hết `MaxConsumerRetryCount` |
| Queue thông báo đọc số | `notification.readings` | Durable (`sensor.reading.processed`) → `NotificationService` |
| Queue cảnh báo realtime | `notification.alerts` | Durable (`sensor.alert.triggered`) → `NotificationService` |
| Queue kiểm toán độc lập | `audit.alerts` | Durable (`sensor.alert.triggered`) → `AuditService` |

## 5. Kịch bản kiểm thử chịu lỗi & phục hồi

1. **Dừng tạm thời `monitor-worker`:** `SensorSimulator` và `SensorApi` vẫn tiếp nhận dữ liệu bình thường; message tích lũy an toàn trong `sensor.readings`. Khi bật lại `monitor-worker`, toàn bộ bản ghi tồn đọng được xử lý và đồng bộ vào PostgreSQL.
2. **Dừng tạm thời `notification-service`:** Dữ liệu vẫn được lưu PostgreSQL và ghi audit qua `AuditService`. Client Dashboard tự reconnect SignalR với `withAutomaticReconnect` và tải lại dữ liệu mới nhất ngay khi kết nối phục hồi.
3. **Dừng tạm thời `audit-service`:** Luồng giám sát chính và cảnh báo realtime vẫn chạy bình thường; các alert được giữ trong queue `audit.alerts` để ghi bổ sung khi `audit-service` khởi động lại.
4. **Dừng tạm thời `sensor-api` hoặc `rabbitmq`:** `SensorSimulator` tự đệm các bản ghi chưa gửi được vào `Channel<PendingReading>` cục bộ và phát bù tự động khi API/Broker hoạt động trở lại.
