# Dàn ý Quyển báo cáo Bài tập lớn — Đề tài 06: Hệ thống giám sát cảm biến IoT

Tài liệu này cung cấp cấu trúc chuẩn cho **Quyển báo cáo bài tập lớn** học phần **Phát triển ứng dụng phân tán**, đối chiếu trực tiếp với mã nguồn trong repository.

## Chương 1. Tổng quan bài toán và phân tích yêu cầu
1. **Đặt vấn đề & mục tiêu đề tài**
   - Bài toán tiếp nhận dữ liệu từ nhiều cảm biến IoT giả lập, lưu trữ tập trung, hiển thị trạng thái gần thời gian thực và phát cảnh báo khi vượt ngưỡng cấu hình.
2. **Yêu cầu chức năng (8 chức năng cốt lõi)**
   - Đăng ký thông tin cảm biến (`POST /sensors`).
   - Tiếp nhận dữ liệu đo từ nhiều cảm biến giả lập (`POST /sensors/{id}/readings`).
   - Đưa dữ liệu đo vào hàng đợi RabbitMQ (`iot.events`, `sensor.readings`).
   - Worker lưu PostgreSQL và kiểm tra ngưỡng cảnh báo (`MonitorWorker`).
   - Phát sự kiện khi vượt ngưỡng (`sensor.alert.triggered`).
   - Đẩy cảnh báo realtime tới Dashboard (`NotificationService` qua SignalR `/hubs/alerts`).
   - Tra cứu dữ liệu gần nhất (`GET /sensors/{id}/readings/latest`) và lịch sử theo khoảng thời gian (`GET /sensors/{id}/readings`).
3. **Yêu cầu phi chức năng & kỹ thuật**
   - C#, `.NET 10`, ASP.NET Core Minimal API, PostgreSQL, RabbitMQ, SignalR.
   - Đóng gói mỗi service `.NET` bằng `Dockerfile` riêng, điều phối qua `docker-compose.yml` và giao tiếp bằng service name trên Docker network `iot-network`.
   - Tách cấu hình môi trường, logging theo dõi theo `CorrelationId`, khả năng phục hồi khi thành phần tạm dừng.

## Chương 2. Kiến trúc hệ thống và các cơ chế giao tiếp phân tán
1. **Kiến trúc tổng thể (kèm sơ đồ trong `docs/ARCHITECTURE.md`)**
   - Phân tách 5 service `.NET` độc lập (`SensorApi`, `MonitorWorker`, `NotificationService`, `AuditService`, `DashboardWeb`, `SensorSimulator`) cùng `PostgreSQL` và `RabbitMQ`.
2. **Các cơ chế giao tiếp phân tán đã áp dụng**
   - **REST (HTTP/JSON):** Giao tiếp đồng bộ giữa `SensorSimulator`/`DashboardWeb` và `SensorApi` (trả `202 Accepted` khi đã xếp hàng xử lý đọc số).
   - **Message Queue (RabbitMQ Topic Exchange + DLX):** Tách rời khâu tiếp nhận với khâu lưu trữ/kiểm tra ngưỡng; hỗ trợ publish/subscribe nhiều consumer (`NotificationService` và `AuditService` cùng nhận `sensor.alert.triggered` qua 2 queue riêng).
   - **WebSocket / SignalR:** Đẩy sự kiện `ReadingUpdated` và `AlertTriggered` từ `NotificationService` tới trình duyệt theo thời gian thực.
3. **Cơ chế chịu lỗi & phục hồi (Resilience)**
   - Kết nối lại tự động với exponential backoff (`RabbitMqConnectionManager`).
   - Hàng đợi bền vững (`durable: true`, `Persistent = true`) và Dead-Letter Queue (`sensor.readings.dlq`) sau `MaxConsumerRetryCount` lần thử lại.
   - Idempotent consumer tại `MonitorWorker` (theo `ReadingId`) và `AuditService`.
   - Bộ đệm `Channel<PendingReading>` tại `SensorSimulator` khi API/Broker gián đoạn.

## Chương 3. Thiết kế chi tiết các thành phần
1. **Thiết kế cơ sở dữ liệu PostgreSQL (`SensorData`)**
   - Bảng `sensors` và `sensor_readings`, chỉ mục `(SensorId, MeasuredAt DESC)` và `(IsAlert, ProcessedAt DESC)`, khởi tạo an toàn bằng PostgreSQL advisory lock.
2. **Thiết kế API & Integration Events (`BuildingBlocks`)**
   - Danh sách các DTO (`CreateSensorRequest`, `SensorDto`, `SensorReadingDto`, `ReadingHistoryResponse`, `SensorStatsDto`, `AuditSummaryDto`).
   - Danh sách Integration Events (`SensorReadingReceivedEvent`, `SensorReadingProcessedEvent`, `SensorAlertTriggeredEvent`).
3. **Thiết kế giao diện Dashboard & Client giả lập**
   - `SensorSimulator`: chạy song song nhiều cảm biến, cấu hình xác suất vượt ngưỡng.
   - `DashboardWeb`: hiển thị trạng thái service (`/api/system-health`), biểu đồ SVG, lọc lịch sử, xuất CSV và nút test gửi vượt ngưỡng.

## Chương 4. Triển khai, kết quả thực nghiệm và đánh giá
1. **Triển khai với Docker & Docker Compose**
   - Giải thích biến môi trường (`.env.example`), Docker network, volume dữ liệu (`postgres_data`, `rabbitmq_data`, `audit_logs`).
2. **Kết quả kiểm thử**
   - Kết quả chạy unit test (`dotnet test IotSensorMonitoring.slnx`).
   - Kết quả chạy thực tế hệ thống (`scripts/smoke-test.ps1` và ảnh chụp Dashboard, RabbitMQ Management UI, log theo `CorrelationId`).
   - Kết quả minh họa kịch bản dừng/khởi động lại `monitor-worker`, `notification-service`, `audit-service`.
3. **Đánh giá ưu điểm, hạn chế và hướng phát triển**
   - Ưu điểm: tách biệt trách nhiệm rõ ràng, dễ mở rộng thêm subscriber (như `AuditService`), phục hồi tốt khi gián đoạn cục bộ.
   - Hướng mở rộng: xác thực JWT/API Key cho sensor, gom metric Prometheus/Grafana, triển khai Kubernetes/Scale nhiều replica `MonitorWorker`.

---

## Checklist chuẩn bị bảo vệ trên máy cá nhân
1. Chạy `git status` đảm bảo mã nguồn trên máy khớp với `origin/main` trên GitHub.
2. Chạy `dotnet test IotSensorMonitoring.slnx` xác nhận toàn bộ unit tests đều xanh.
3. Bật Docker Desktop và chạy `docker compose up --build`.
4. Chạy `.\scripts\smoke-test.ps1` để kiểm tra thông suốt toàn luồng từ API → RabbitMQ → Worker → PostgreSQL → AuditService.
5. Mở sẵn 2 tab trình duyệt:
   - Dashboard: `http://localhost:5000`
   - RabbitMQ Management: `http://localhost:15672` (`iot_mq` / `iot_mq_password_123`)
6. Sẵn sàng demo 3 thao tác trực tiếp:
   - Đăng ký cảm biến mới hoặc bấm **Test vượt ngưỡng** trên Dashboard để thấy SignalR cập nhật tức thì.
   - Tra cứu lịch sử theo khoảng thời gian & xuất CSV.
   - Chạy `docker compose stop monitor-worker` → quan sát queue `sensor.readings` tăng trên RabbitMQ UI → `docker compose start monitor-worker` để chứng minh xử lý bù không mất dữ liệu.
