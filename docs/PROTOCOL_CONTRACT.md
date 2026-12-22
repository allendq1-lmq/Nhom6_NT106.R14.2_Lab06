# ENT Clinic — Protocol Contract (F1 Handoff)

Tài liệu đặc tả giao thức TCP tự viết cho **Đề B (Phòng khám Tai Mũi Họng — NT106.R14.2)**, dùng chung cho toàn bộ các module **F1, F2, F3, F4, F5**.

> **Ràng buộc tầng mạng:** Toàn bộ giao tiếp chạy trên **TCP Socket thuần** (`System.Net.Sockets`). Không sử dụng SignalR, gRPC, WebSocket có sẵn hay thư viện RPC sinh mã.

---

## 1. Kiến trúc Solution

```text
EntClinic.sln
├── src/EntClinic.Protocol/   # Class Library dùng chung: FrameCodec, MsgType, DTO, Sha256Helper
├── src/EntClinic.Server/     # TCP Server async + SQLite + FileTransferManager + IClinicRepository
├── src/EntClinic.Client/     # WinForms Client shell + NetClient (auto-reconnect, chunk upload)
└── tests/EntClinic.Tests/    # xUnit unit & integration tests (sticky packet, D5, D6)
```

---

## 2. Custom TCP Framing (Wire Format)

Mỗi gói tin trên đường truyền TCP có cấu trúc cố định:

```text
+--------------------------+--------------------+-----------------------------+
|  Length (4 bytes, BE)    |  MsgType (1 byte)  |  Payload (Length bytes)     |
+--------------------------+--------------------+-----------------------------+
```

- **`Length` (4 bytes, Big-Endian `Int32`)**: chỉ tính số byte của phần `Payload` (không gồm 5 byte header). Giới hạn an toàn: `0 <= Length <= 16,777,216` (16 MB).
- **`MsgType` (1 byte)**:
  - `0x01` — `Command` (JSON UTF-8, Client -> Server)
  - `0x02` — `Response` (JSON UTF-8, Server -> Client)
  - `0x03` — `Event` (JSON UTF-8, Server push / Broadcast tới toàn bộ Client)
  - `0x04` — `FileChunk` (Binary, Client -> Server)
- **Xử lý sticky packet & partial read**: `FrameCodec.ReadFrameAsync` luôn đọc vòng lặp cho đủ đúng 5 byte header, sau đó đọc vòng lặp đủ `Length` byte payload.

---

## 3. Cấu trúc JSON (camelCase)

### 3.1. `Command` (`0x01`) — Client -> Server

```json
{
  "clientRequestId": "5d2a9f4a8c1b4c8ea3a1e9f0c2b8a101",
  "action": "REGISTER_PATIENT",
  "clientId": "RECEPTION-1",
  "data": {
    "patientCode": "BN-001",
    "fullName": "Nguyen Van A",
    "hasAppointment": true,
    "pendingOrderRoom": null
  }
}
```

- `clientRequestId` (UUID / chuỗi không rỗng): **bắt buộc** cho mọi lệnh để đảm bảo **Idempotency (D5)**. Khi rớt mạng và retry cùng `clientRequestId`, Server trả về kết quả cũ kèm `"isDuplicate": true` mà không cấp STT mới.

### 3.2. `Response` (`0x02`) — Server -> Client

Thành công:
```json
{
  "clientRequestId": "5d2a9f4a8c1b4c8ea3a1e9f0c2b8a101",
  "ok": true,
  "errorCode": null,
  "errorMessage": null,
  "data": {
    "queueNumber": 1,
    "visitId": "V-20261222-0001",
    "patientCode": "BN-001",
    "fullName": "Nguyen Van A",
    "hasAppointment": true,
    "status": 0,
    "registeredAtUtc": "2026-12-22T06:00:00Z"
  },
  "isDuplicate": false
}
```

Lỗi:
```json
{
  "clientRequestId": "5d2a9f4a8c1b4c8ea3a1e9f0c2b8a101",
  "ok": false,
  "errorCode": "CHECKSUM_MISMATCH",
  "errorMessage": "SHA-256 mismatch. Expected ..., computed ...",
  "data": null,
  "isDuplicate": false
}
```

### 3.3. `Event` (`0x03`) — Server Broadcast -> All Clients

```json
{
  "eventType": "PATIENT_REGISTERED",
  "timestampUtc": "2026-12-22T06:00:00Z",
  "data": {
    "queueNumber": 1,
    "visitId": "V-20261222-0001",
    "patientCode": "BN-001",
    "fullName": "Nguyen Van A",
    "hasAppointment": true,
    "status": 0,
    "registeredAtUtc": "2026-12-22T06:00:00Z"
  }
}
```

---

## 4. Định dạng gói `FileChunk` (`0x04`) — D6

Payload bên trong gói `0x04`:

```text
+------------------------------+---------------------------+-------------------------+
| MetaLength (4 bytes, BE)     | Metadata (JSON UTF-8)     | Raw Chunk Bytes         |
+------------------------------+---------------------------+-------------------------+
```

Metadata JSON:
```json
{
  "requestId": "a1b2c3d4e5f6...",
  "visitId": "V-20261222-0001",
  "fileName": "endoscopy_01.png",
  "fileCategory": "endoscopy",
  "chunkIndex": 0,
  "totalChunks": 40,
  "totalSize": 2621440,
  "sha256": "<64-char lowercase hex SHA-256>"
}
```

- Kích thước chunk cố định cho mọi non-final chunk: `FileChunkPacket.DefaultChunkSize = 65536` (64 KB); chunk cuối có thể nhỏ hơn hoặc bằng 64 KB. `totalChunks` phải bằng `ceil(totalSize / 65536)`.
- Mỗi gói `0x04` được Server phản hồi bằng một gói `MsgType.Response` (`0x02`) có `clientRequestId = chunk.requestId` (ACK từng chunk).
- Server ghi từng chunk vào `storage/.tmp/<sha256(requestId)>.part` bất đồng bộ (tách khỏi vòng lặp nhận lệnh, giới hạn concurrency).
- Khi đủ `totalChunks`, Server tính lại SHA-256 trên đĩa, đối chiếu bằng `CryptographicOperations.FixedTimeEquals`.
  - **Khớp**: di chuyển file sang `storage/<category>/<fileId>_<safeFileName>`, lưu metadata vào SQLite (`FileMetadata`), trả `ChunkAckResult` (`completed: true`) và broadcast `FILE_UPLOADED`.
  - **Không khớp**: xóa file `.part`, trả lỗi `CHECKSUM_MISMATCH`.
  - **Retry sau khi hoàn tất**: Server tra cứu `FileMetadata` theo `requestId` trong SQLite và trả lại `FileUploadResult` gốc với `"isDuplicate": true`.

---

## 5. Danh sách Action, Event, Error Code & PatientStatus

### Actions (`ProtocolActions`)
| Action | Mô tả |
| --- | --- |
| `PING` | Kiểm tra kết nối, trả thời gian server & số client online |
| `REGISTER_PATIENT` | Đăng ký khám (idempotent theo `clientRequestId`, cấp STT duy nhất + mã `H-xxx`/`V-xxx`, tự định tuyến chỉ định treo D3) |
| `CALL_NEXT` | Gọi số tiếp theo (P1 dùng F2 Scheduler 1R:1N + 2H:1V; P2/P3/P4 dùng FIFO) |
| `GET_QUEUE_SNAPSHOT` | Lấy ảnh chụp hàng chờ 4 phòng kèm vị trí `#1..#N` & trạng thái bộ lập lịch F2 |
| `GET_PATIENT_POSITION` | Tra cứu vị trí đứng chính xác của một bệnh nhân (D2) |
| `ORDER_PARACLINICAL` | Bác sĩ P1 chỉ định đo thính lực (P2) hoặc nội soi (P3) — từ chối trùng trong cùng lượt khám (D3) |
| `COMPLETE_ROOM` | P2/P3 đánh dấu hoàn tất -> chuyển về `DA_QUAY_LAI_P1` và trả vị trí mới tại P1 (D2/D3) |
| `ISSUE_PRESCRIPTION` | Bác sĩ P1 kê toa (+ chỉ định tái khám P2/P3 & ngày tái khám) -> `CHO_QUAY_THUOC` (D7) |
| `DISPENSE_MEDICINE` | Quầy thuốc (P4) phát thuốc -> `HOAN_TAT` (từ chối kèm lý do nếu chưa có toa — D7) |
| `CREATE_PENDING_ORDER` | Tạo chỉ định treo cho lần tái khám kế tiếp (D3) |
| `GET_SESSION_SUMMARY` | Thống kê tổng kết cuối buổi & kiểm chứng trạng thái không kẹt (D7) |
| `BROADCAST_MESSAGE` | Gửi thông báo hệ thống tới tất cả client |
| `GET_FILE_METADATA` | Tra cứu metadata file đã upload theo `fileId` |

### Events (`ProtocolEvents`)
- `PATIENT_REGISTERED`
- `NEXT_CALLED`
- `PATIENT_STATUS_CHANGED`
- `QUEUE_UPDATED`
- `PRESCRIPTION_ISSUED`
- `MEDICINE_DISPENSED`
- `FILE_UPLOADED`
- `SYSTEM_NOTICE`

### Error Codes (`ProtocolErrorCodes`)
- `BAD_REQUEST`
- `UNKNOWN_ACTION`
- `MISSING_REQUEST_ID`
- `CHECKSUM_MISMATCH`
- `FILE_TRANSFER_ERROR`
- `NOT_FOUND`
- `INTERNAL_ERROR`
- `INVALID_STATE_TRANSITION`
- `DUPLICATE_ORDER`
- `NO_PRESCRIPTION`
- `ALREADY_DISPENSED`
- `DUPLICATE_PRESCRIPTION`
- `INVALID_ROOM`

> Chi tiết luật hàng đợi D1/D2, chứng minh toán học, bảng tính tay và sơ đồ máy trạng thái xem tại [`docs/QUEUE_SCHEDULING_SPEC.md`](./QUEUE_SCHEDULING_SPEC.md).

### `PatientStatus` (dùng chung với F2/F3/F4/F5)
`CHO_PHONG_1`, `DANG_KHAM_P1`, `CHO_PHONG_2`, `CHO_PHONG_3`, `DA_QUAY_LAI_P1`, `CHO_QUAY_THUOC`, `HOAN_TAT`.

---

## 6. Hướng dẫn tích hợp cho các thành viên

- **F2 (Queue Scheduler & State Machine)**:
  - Thay thế stub tại nhánh `ProtocolActions.CallNext` trong `EntTcpServer.ProcessCommandAsync` bằng engine lập lịch có cam kết số cho D1/D2/D3/D7.
  - Bổ sung action mới vào `ProtocolActions` và DTO vào `ProtocolDtos.cs`.
- **F3 (Database Schema & Crash Recovery)**:
  - Mở rộng `IClinicRepository` và `SqliteClinicRepository` với các bảng `Patients`, `Visits`, `Prescriptions`, `PendingOrders`, `QueueEntries`, `EndoscopyResults`, `AudiometryResults`.
  - Giữ nguyên bảng `IdempotencyLogs`, constraint `UNIQUE(queue_number)` và chế độ `WAL` + `synchronous = FULL`.
- **F4 (Quầy nhận bệnh & Phòng 1)**:
  - Tái sử dụng trực tiếp `NetClient`:
    - `await client.ConnectAsync(ip, port)`
    - `await client.SendCommandAsync(ProtocolActions.RegisterPatient, payload, clientRequestId)` (giữ nguyên `clientRequestId` khi retry sau rớt mạng để đáp ứng D5).
    - Lắng nghe `client.EventReceived` và marshal về UI thread qua `BeginInvoke` / `InvokeAsync`.
- **F5 (Phòng 2, Phòng 3 & Quầy thuốc)**:
  - Dùng `await client.UploadFileAsync(filePath, visitId, "endoscopy", progress)` để upload ảnh nội soi >= 2MB không chặn UI gọi số (D6).
  - Kiểm tra nguyên vẹn trên máy Server bằng:
    ```powershell
    Get-FileHash -Algorithm SHA256 <duong_dan_file>
    ```

---

## 7. Chạy Server cục bộ / LAN

```powershell
dotnet run --project src/EntClinic.Server -- --ip 0.0.0.0 --port 5000 --db ent_clinic.db --storage storage
```
