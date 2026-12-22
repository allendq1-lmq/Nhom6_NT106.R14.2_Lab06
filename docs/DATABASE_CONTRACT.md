# ENT Clinic — Database Schema & Crash Recovery Contract (F3 Handoff)

Tài liệu đặc tả tầng lưu trữ SQLite, giao dịch idempotent, và khôi phục sự cố (crash recovery) cho **Đề B (NT106.R14.2 — Nhóm 6)** do **F3 (Lưu Kiện Hào)** phụ trách.

## 1. Cấu hình độ bền (Durability Pragmas)

Mọi kết nối SQLite đều bật:
- `PRAGMA journal_mode = WAL;`
- `PRAGMA synchronous = FULL;`
- `PRAGMA foreign_keys = ON;`
- `PRAGMA busy_timeout = 5000;`

Toàn bộ lệnh ghi chạy trong transaction mức cô lập `Serializable` (`BEGIN IMMEDIATE` trên `Microsoft.Data.Sqlite`) kết hợp khóa tuần tự `_writeLock` để đảm bảo **D4** (không mất dữ liệu khi tắt cứng tiến trình Server bằng Task Manager) và **D5** (không trùng `queue_number` khi 2 quầy gửi đồng thời).

## 2. Sơ đồ quan hệ (ER Diagram)

```mermaid
erDiagram
    Patients ||--o{ Visits : "has"
    Visits ||--|| QueueEntries : "tracked_in"
    Visits ||--o{ PendingOrders : "orders"
    Visits ||--o| Prescriptions : "prescribes"
    Visits ||--o{ EndoscopyResults : "records"
    Visits ||--o{ AudiometryResults : "records"
    FileMetadata |o--o{ EndoscopyResults : "links_to"
    FileMetadata |o--o{ AudiometryResults : "links_to"
    Patients ||--o{ PendingOrders : "carries"
    Patients ||--o{ Prescriptions : "receives"
    Patients ||--o{ EndoscopyResults : "history"
    Patients ||--o{ AudiometryResults : "history"
```

### Danh sách bảng chính
| Bảng | Mục đích | Ràng buộc nổi bật |
| --- | --- | --- |
| `IdempotencyLogs` | Lưu cache phản hồi theo `client_request_id` (F1/D5) | `PRIMARY KEY(client_request_id)` |
| `Registrations` | Bảng tương thích F1 giữ nguyên API/test cũ | `UNIQUE(queue_number)`, `UNIQUE(visit_id)` |
| `FileMetadata` | Metadata file upload qua TCP chunk (F1/D6) | `UNIQUE(request_id)` |
| `Patients` | Hồ sơ bệnh nhân cũ/mới | `PRIMARY KEY(patient_code)` |
| `Visits` | Mỗi lượt khám của bệnh nhân | `UNIQUE(queue_number)`, `CHECK(status IN ...)` |
| `QueueEntries` | Vị trí đứng bền vững trong hàng đợi (D4) | `UNIQUE(visit_id)`, `UNIQUE(queue_number)`, `UNIQUE(sequence)` |
| `PendingOrders` | Chỉ định nội soi/thính lực trong lần khám hoặc tái khám (D3) | Partial unique index `UX_PendingOrders_SameVisit` |
| `Prescriptions` | Toa thuốc, ngày tái khám, trạng thái đã phát (D6/D7) | `UNIQUE(visit_id)` |
| `EndoscopyResults` | Kết quả nội soi + đường dẫn ảnh + SHA-256 + thời gian (D6) | `FK(visit_id, patient_code, file_id)` |
| `AudiometryResults` | Kết quả thính lực đồ + đường dẫn ảnh + SHA-256 + thời gian (D6) | `FK(visit_id, patient_code, file_id)` |

## 3. Đảm bảo khôi phục sự cố (D4)

- Bảng `QueueEntries` lưu đầy đủ: `room_name`, `status`, `priority`, `sort_order`, `sequence`, `is_returned`, `waiting_turns`.
- Khi Server khởi động lại sau khi bị tắt cứng, `QueueRecoveryService.RecoverAsync()` đọc lại toàn bộ hàng đợi đang chờ theo thứ tự tất định:
  ```sql
  ORDER BY room_name ASC, priority ASC, sort_order ASC, sequence ASC
  ```
- Không cấp số thứ tự mới, không làm mất bệnh nhân, không làm thay đổi thứ tự đứng trước khi mất điện.

## 4. Hướng dẫn tích hợp cho F2 / F4 / F5

- **F2 (Queue Scheduler & State Machine)**:
  - Gọi `GetRecoverableEntriesAsync()` để khôi phục state nội bộ khi Server khởi động.
  - Gọi `UpdateQueuePositionAsync(...)` mỗi khi gọi số, chuyển phòng, hoặc chèn người quay lại P1.
  - Gọi `CreatePendingOrderAsync(...)` (tự động từ chối `DUPLICATE_ORDER` kể cả khi chỉ định đã `COMPLETED` trong cùng lần khám — D3).
  - Gọi `MarkPrescriptionDispensedAsync(...)` (tự động từ chối `NO_PRESCRIPTION` nếu bệnh nhân chưa có toa — D7).
- **F4 (Phòng 1 & Quầy nhận bệnh)**:
  - Gọi `GetPatientHistoryAsync(patientCode)` để hiển thị toa cũ, ảnh nội soi, ảnh thính lực đồ kèm mô tả và thời gian thực hiện (D6).
- **F5 (Phòng 2, Phòng 3 & Quầy thuốc)**:
  - Sau khi upload chunk xong (`FileUploadResult`), gắn file vào lượt khám bằng `SaveEndoscopyResultAsync(...)` hoặc `SaveAudiometryResultAsync(...)`.

## 5. Script SQL kiểm chứng khi Demo

- [`docs/sql/verify_d4_recovery.sql`](./sql/verify_d4_recovery.sql): Đối chiếu trạng thái & vị trí hàng đợi trước/sau khi tắt cứng Server.
- [`docs/sql/verify_d5_idempotency.sql`](./sql/verify_d5_idempotency.sql): Đếm tổng bệnh nhân & phát hiện trùng số thứ tự.
- [`docs/sql/verify_d7_summary.sql`](./sql/verify_d7_summary.sql): Tổng kết cuối buổi, đối soát đăng ký & phát hiện trạng thái kẹt.
