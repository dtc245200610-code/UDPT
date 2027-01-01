# Đề tài 06 — Hệ thống Giám sát Cảm biến IoT

Hệ thống phân tán tiếp nhận dữ liệu từ nhiều cảm biến giả lập, đưa qua hàng đợi RabbitMQ, xử lý lưu trữ và kiểm tra ngưỡng cảnh báo bằng Worker, đồng thời đẩy thông báo và trạng thái gần thời gian thực (realtime) đến Dashboard thông qua SignalR.

## 1. Kiến trúc hệ thống

```text
SensorSimulator (Console) ──REST──► SensorApi (.NET 10 Minimal API) ──► RabbitMQ (iot.events)
                                            │                                  │
                                            ▼                                  ▼
                                       PostgreSQL ◄──────────────────── MonitorWorker (.NET Worker)
                                                                               │
                                                                 [vượt ngưỡng / processed]
                                                                               ▼
DashboardWeb (Web App) ◄──SignalR── NotificationService ◄──────────────── RabbitMQ
```

### Các thành phần chính
- **`src/BuildingBlocks`**: Contracts (`SensorReadingReceivedEvent`, `SensorReadingProcessedEvent`, `SensorAlertTriggeredEvent`, API DTOs), `ThresholdEvaluator`, khai báo topology RabbitMQ (`RabbitMqTopology`) và `RabbitMqConnectionManager` có cơ chế tự kết nối lại.
- **`src/SensorData`**: `IotDbContext` (EF Core + PostgreSQL), các entity `SensorEntity`, `SensorReadingEntity`, và khởi tạo schema an toàn bằng PostgreSQL advisory lock.
- **`src/SensorApi`**: ASP.NET Core Minimal API (.NET 10) cung cấp các endpoint đăng ký cảm biến, tiếp nhận dữ liệu đo (đưa vào RabbitMQ), tra cứu dữ liệu mới nhất, tra cứu lịch sử theo khoảng thời gian, kiểm tra `/health`.
- **`src/MonitorWorker`**: Worker Service lắng nghe queue `sensor.readings`, kiểm tra idempotency theo `ReadingId`, lưu PostgreSQL, đánh giá ngưỡng cảnh báo (`Value > AlertThreshold`), phát sự kiện `sensor.reading.processed` và `sensor.alert.triggered`. Hỗ trợ Dead-Letter Queue (`sensor.readings.dlq`) cho message hỏng hoặc sensor không tồn tại.
- **`src/NotificationService`**: ASP.NET Core + SignalR Hub (`/hubs/alerts`), tiêu thụ sự kiện từ `notification.readings` và `notification.alerts`, đẩy `ReadingUpdated` và `AlertTriggered` realtime tới client.
- **`src/AuditService`**: Subscriber độc lập lắng nghe queue `audit.alerts` trên RabbitMQ, ghi log kiểm toán dạng JSON Lines (`alerts.jsonl`) và cung cấp API `/audit/alerts`, `/audit/summary`.
- **`src/SensorSimulator`**: Ứng dụng Console giả lập nhiều cảm biến chạy song song (`temp-01`, `hum-01`, `co2-01`, `power-01`), tự động đăng ký cảm biến và có bộ đệm local (`Channel`) để phục hồi khi API/Broker tạm gián đoạn.
- **`src/DashboardWeb`**: Web App hiển thị trạng thái cảm biến gần thời gian thực, luồng cảnh báo SignalR, biểu đồ SVG + bảng tra cứu lịch sử, thống kê Min/Max/Avg & Audit summary, và form test đăng ký/gửi dữ liệu thủ công.

Xem sơ đồ kiến trúc chi tiết tại [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) và dàn ý báo cáo + checklist bảo vệ tại [docs/REPORT_OUTLINE.md](docs/REPORT_OUTLINE.md).

## 2. API tối thiểu & mở rộng

| Method | Endpoint | Mô tả |
|---|---|---|
| `POST` | `/sensors` | Đăng ký thông tin cảm biến mới |
| `GET` | `/sensors` | Lấy danh sách cảm biến kèm bản ghi mới nhất |
| `POST` | `/sensors/{id}/readings` | Tiếp nhận dữ liệu đo và đẩy vào hàng đợi RabbitMQ (`202 Accepted`) |
| `GET` | `/sensors/{id}/readings/latest` | Tra cứu dữ liệu đo gần nhất của cảm biến |
| `GET` | `/sensors/{id}/readings` | Tra cứu lịch sử theo khoảng thời gian (`from`, `to`, `status`, `limit`) |
| `GET` | `/sensors/{id}/stats` | Thống kê số mẫu, tỷ lệ cảnh báo, Min/Max/Avg của cảm biến |
| `GET` | `/stats/overview` | Thống kê tổng quan toàn hệ thống |
| `PUT` | `/sensors/{id}/threshold` | Cập nhật ngưỡng cảnh báo của cảm biến |
| `GET` | `/alerts` | Lấy danh sách cảnh báo gần đây |
| `GET` | `/audit/summary` | *(AuditService - port 5003)* Tổng hợp số lần cảnh báo theo cảm biến |
| `GET` | `/health` | Kiểm tra trạng thái hoạt động của service |

## 3. Yêu cầu môi trường

- Docker & Docker Compose (khuyến nghị để chạy toàn bộ hệ thống).
- Hoặc .NET SDK 10.0+ (nếu build/chạy unit test trực tiếp trên máy).

## 4. Hướng dẫn cài đặt, build và chạy với Docker Compose

1. (Tùy chọn) Tạo file `.env` từ mẫu nếu muốn thay đổi port hoặc mật khẩu mặc định:
   ```bash
   cp .env.example .env
   ```

2. Build và khởi chạy toàn bộ hệ thống:
   ```bash
   docker compose up --build
   ```

3. Truy cập các thành phần sau khi khởi động xong:
   - **Dashboard Web (Realtime UI):** http://localhost:5000
   - **Sensor API:** http://localhost:5001 (ví dụ `GET http://localhost:5001/sensors`)
   - **Notification Service (SignalR Hub):** http://localhost:5002/hubs/alerts
   - **Audit Service:** http://localhost:5003/audit/summary
   - **RabbitMQ Management UI:** http://localhost:15672 (user/pass mặc định: `iot_mq` / `iot_mq_password_123`)
   - **PostgreSQL:** `localhost:5432` (`iot_monitoring`, user `iot_user`)

4. Dừng hệ thống:
   ```bash
   docker compose down
   ```
   (Thêm `-v` nếu muốn xóa sạch volume dữ liệu PostgreSQL và RabbitMQ.)

## 5. Minh họa khả năng chịu lỗi & phục hồi (Demo bảo vệ)

- **Tạm dừng `MonitorWorker`:**
  ```bash
  docker compose stop monitor-worker
  ```
  `SensorSimulator` vẫn gửi dữ liệu qua `SensorApi` vào queue `sensor.readings` trên RabbitMQ. Khi chạy lại:
  ```bash
  docker compose start monitor-worker
  ```
  Worker tự động tiêu thụ toàn bộ các bản ghi đang chờ trong hàng đợi, lưu PostgreSQL và phát cảnh báo bù.

- **Tạm dừng `NotificationService`:**
  ```bash
  docker compose stop notification-service
  ```
  Hệ thống tiếp nhận và lưu DB vẫn hoạt động bình thường; Dashboard báo mất kết nối SignalR và tự động thử kết nối lại. Khi khởi động lại `notification-service`, Dashboard tự reconnect và tải lại trạng thái mới nhất.

- **Tạm dừng `SensorApi` hoặc `RabbitMQ`:**
  `SensorSimulator` tự giữ dữ liệu vào bộ đệm nội bộ và gửi bù khi service khôi phục; các service sử dụng RabbitMQ tự động reconnect bằng cơ chế retry/backoff.

## 6. Kiểm thử (Unit Tests & Smoke Test)

Chạy kiểm thử đơn vị (không cần Docker):
```bash
dotnet test IotSensorMonitoring.slnx
```

Chạy kiểm thử thông suốt toàn hệ thống sau khi `docker compose up --build`:
```powershell
.\scripts\smoke-test.ps1
```

## 7. Kiểm tra nhanh bằng `curl`

```bash
# 1. Đăng ký cảm biến
curl -X POST http://localhost:5001/sensors \
  -H "Content-Type: application/json" \
  -d "{\"id\":\"demo-01\",\"name\":\"Nhiệt độ Demo\",\"type\":\"Temperature\",\"unit\":\"°C\",\"location\":\"Phòng Lab\",\"alertThreshold\":30}"

# 2. Gửi dữ liệu vượt ngưỡng
curl -X POST http://localhost:5001/sensors/demo-01/readings \
  -H "Content-Type: application/json" \
  -d "{\"value\":36.5}"

# 3. Tra cứu bản ghi mới nhất
curl http://localhost:5001/sensors/demo-01/readings/latest

# 4. Tra cứu lịch sử theo trạng thái Alert
curl "http://localhost:5001/sensors/demo-01/readings?status=Alert&limit=20"
```
