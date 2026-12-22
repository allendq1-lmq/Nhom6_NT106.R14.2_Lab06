# Nhóm 6 — NT106.R14.2 — Bài thực hành số 6

Kho lưu trữ (repository) dùng để quản lý mã nguồn và tài liệu cho **Bài thực hành số 6** môn **Lập trình mạng căn bản (NT106.R14.2)**.

## Thành viên nhóm

| STT | MSSV | Họ và tên | GitHub |
| :---: | :---: | :--- | :--- |
| 1 | 25521492 | Lê Minh Quân | [@allendq1-lmq](https://github.com/allendq1-lmq) |
| 2 | 25520966 | Vũ Tuấn Kiệt | [@tunkiet1306-design](https://github.com/tunkiet1306-design) |
| 3 | 25520503 | Lưu Kiện Hào | [@kienhao336](https://github.com/kienhao336) |
| 4 | 25520459 | Trần Lê Hoàng Gia | [@GiaTranLeHoang](https://github.com/GiaTranLeHoang) |
| 5 | 25520632 | Ngô Quốc Hưng | [@ngoquochung1407_code](https://github.com/ngoquochung1407-code) |

## Quy ước làm việc với Git

- Toàn bộ mã nguồn được quản lý trên repository này.
- Tất cả thành viên trong nhóm đều cần có lịch sử commit rõ ràng (nhóm nào chỉ có một người commit sẽ bị chấm như một người).
- Bảng phân công công việc được ghi tại tệp [`phan_cong.txt`](./phan_cong.txt) và nộp sau buổi demo.
- Mỗi thành viên làm việc trên branch riêng và **không xóa branch của người khác** sau khi merge.

## Cách chạy nhanh

### Trên Visual Studio
- Mở `EntClinic.sln` (mặc định `EntClinic.Server` đã được đặt đầu tiên làm Startup Project).
- Nếu muốn chạy cả Server và Client cùng lúc: chuột phải **Solution `EntClinic`** → **Configure Startup Projects...** → chọn **Multiple startup projects** → đặt **Start** cho `EntClinic.Server` và `EntClinic.Client`.

### Trên PowerShell / CLI
```powershell
# 1. Chạy Server (lắng nghe toàn bộ LAN, port 5000)
dotnet run --project src/EntClinic.Server -- --ip 0.0.0.0 --port 5000

# 2. Chạy Client (mở cửa sổ khác)
dotnet run --project src/EntClinic.Client

# 3. Chạy toàn bộ test
dotnet test EntClinic.sln
```

Xem chi tiết giao thức TCP tại [`docs/PROTOCOL_CONTRACT.md`](./docs/PROTOCOL_CONTRACT.md).
