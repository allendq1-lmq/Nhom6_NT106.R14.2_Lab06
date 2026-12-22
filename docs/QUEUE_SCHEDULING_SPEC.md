# Đặc tả Luật Xếp Hàng Đợi, Máy Trạng Thái & Điều Hướng Lâm Sàng (F2 — Đề B)

- **Môn học:** Lập trình mạng căn bản (`NT106.R14.2`) — **Nhóm 6**
- **Phụ trách F2:** Vũ Tuấn Kiệt (`25520966` — `@tunkiet1306-design`)
- **Nhánh Git:** `feat/f2-queue-scheduler`
- **Kịch bản demo phụ trách chính:** `D1`, `D2` *(giải thích trực tiếp trước giảng viên)*, `D3`, `D7` *(kiểm định trạng thái & tổng kết)*
- **Mã nguồn cài đặt:**
  - `src/EntClinic.Server/Scheduling/QueueSchedulerRules.cs`
  - `src/EntClinic.Server/Scheduling/PatientStateMachine.cs`
  - `src/EntClinic.Server/SqliteClinicRepository.cs`
  - `src/EntClinic.Protocol/QueueProtocolDtos.cs`

---

## 1. Tổng quan mô hình hàng đợi tại Phòng khám Tai Mũi Họng (ENT)

Hệ thống có 4 phòng chuyên môn + 1 quầy nhận bệnh:

| Phòng | Mã chuẩn (`ClinicRooms`) | Quy luật phục vụ |
| --- | --- | --- |
| **Phòng 1 — Bác sĩ khám** | `PHONG_1` | **Lập lịch phân tầng 2 mức (Weighted Round-Robin 2 tầng — Luật 1 + Luật 2)** |
| **Phòng 2 — Đo thính lực** | `PHONG_2` | **FIFO** theo thứ tự vào hàng chờ (`queue_entered_seq`) |
| **Phòng 3 — Nội soi** | `PHONG_3` | **FIFO** theo thứ tự vào hàng chờ (`queue_entered_seq`) |
| **Phòng 4 — Quầy thuốc** | `PHONG_4` | **FIFO** theo thứ tự nhận toa (`queue_entered_seq`) |

### Quy ước cấp số thứ tự khi đăng ký (`REGISTER_PATIENT`)

Mỗi lượt đăng ký được cấp đồng thời **2 định danh bền vững trong CSDL (SQLite)**:
1. **`queueNumber` (số nguyên tăng dần duy nhất toàn cục: `1, 2, 3, ...`)**: gắn ràng buộc `UNIQUE(queue_number)` trong SQLite để đảm bảo tuyệt đối không bao giờ trùng số (D5) và không đổi số sau khi tắt cứng máy chủ (D4).
2. **`ticketCode` (mã số phân loại theo đối tượng — D1)**:
   - Bệnh nhân **Có đặt lịch hẹn trước (`hasAppointment = true`)**: cấp mã **`H-001, H-002, H-003, ...`** (làn `APPOINTED` — `H`).
   - Bệnh nhân **Vãng lai (`hasAppointment = false`)**: cấp mã **`V-001, V-002, V-003, ...`** (làn `WALK_IN` — `V`).
   - Mỗi làn có bộ đếm riêng biệt, độc lập và bền vững trong bảng `SchedulerState`.

---

## 2. Công bố chính thức 2 Luật Lập Lịch Phòng 1 bằng con số (D1 & D2)

Hàng chờ Phòng 1 gồm **3 làn con**, trong mỗi làn đều phục vụ nghiêm ngặt theo **FIFO** (`ORDER BY queue_entered_seq ASC, queue_number ASC`):
- **Làn `R` (`RETURNED`)**: Bệnh nhân đã khám/làm cận lâm sàng xong ở Phòng 2 hoặc Phòng 3 và quay lại Phòng 1 (`DA_QUAY_LAI_P1`).
- **Làn `H` (`APPOINTED`)**: Bệnh nhân mới đăng ký **Có hẹn** (`CHO_PHONG_1`, `hasAppointment = true`).
- **Làn `V` (`WALK_IN`)**: Bệnh nhân mới đăng ký **Vãng lai** (`CHO_PHONG_1`, `hasAppointment = false`).

Gộp làn `H` và làn `V` thành **Nhóm Mới `N`**. Con trỏ trạng thái lập lịch của Phòng 1 được lưu bền vững trong bảng SQLite `SchedulerState` gồm đúng **2 biến**:
- `prefer_returned_next` (`bool`, khởi tạo `true`): xác định lượt tiếp theo ưu tiên nhóm `R` hay nhóm `N`.
- `c = consecutive_appointed_called` (`int ∈ {0, 1, 2}`, khởi tạo `0`): đếm số bệnh nhân **Có hẹn (`H`)** đã gọi liên tiếp trong nhóm `N` kể từ lần gọi Vãng lai (`V`) gần nhất.

### 2.1. Luật 1 (D1) — Xếp thứ tự Có hẹn (`H`) vs Vãng lai (`V`) trong nhóm Mới (`N`)

> **Tỷ lệ cam kết: `2 Có hẹn (H) : 1 Vãng lai (V)`** *(Weighted Round-Robin 2:1)*

Quy tắc chọn khi đến lượt nhóm Mới `N`:
1. Nếu cả `H` và `V` đều còn người:
   - Nếu `c < 2`: gọi đầu làn **`H`**, cập nhật `c ← c + 1`.
   - Nếu `c == 2`: gọi đầu làn **`V`**, đặt lại `c ← 0`.
2. Nếu chỉ còn `H` (`V` rỗng): gọi đầu làn **`H`**, cập nhật `c ← min(c + 1, 2)`. *(Chặn trần ở `2` để khi có người Vãng lai mới đến sau một chuỗi dài người Có hẹn, người Vãng lai đó được phục vụ ngay ở chu kỳ kế tiếp mà không phải chờ thêm 2 lượt nữa.)*
3. Nếu chỉ còn `V` (`H` rỗng): gọi đầu làn **`V`**, đặt lại `c ← 0`.
4. Sau mỗi lần gọi một bệnh nhân thuộc nhóm Mới `N`, đặt `prefer_returned_next ← true`.

#### Cam kết bằng số cho D1 (không đẩy lùi vô hạn):
- Khi không có người quay lại (`R = ∅`):
  - **Người Vãng lai đầu hàng (`V1`)**: chờ **tối đa 2 lượt** (được gọi chậm nhất ở **lượt thứ 3**), bất kể có 10 hay 1.000 người Có hẹn đăng ký liên tục!
  - **Người Vãng lai thứ $k$ (`Vk`)**: chờ **tối đa $3k - 1$ lượt** (được gọi chậm nhất ở **lượt thứ $3k$**).
  - Cụ thể ở **D1 Lượt 2** (10 Có hẹn + 2 Vãng lai): **`V1` chắc chắn được gọi ở lượt ≤ 3**, **`V2` chắc chắn được gọi ở lượt ≤ 6**.

---

### 2.2. Luật 2 (D2) — Chèn vị trí khi bệnh nhân Quay lại Phòng 1 (`R`) vs Nhóm Mới (`N`)

> **Tỷ lệ cam kết: `1 Quay lại (R) : 1 Mới (N)`** *(Luân phiên nghiêm ngặt — Strict Alternating 1:1)*

Quy tắc chọn tại Phòng 1:
1. Nếu cả `R` và `N` đều còn người:
   - Nếu `prefer_returned_next == true`: gọi đầu làn **`R`**, lật `prefer_returned_next ← false` *(giữ nguyên biến `c`)*.
   - Nếu `prefer_returned_next == false`: gọi theo **Luật 1** từ nhóm **`N`**, lật `prefer_returned_next ← true`.
2. Nếu chỉ còn `R` (`N` rỗng): gọi đầu làn **`R`**, đặt `prefer_returned_next ← false` *(để ngay khi có người mới đến, người mới được ưu tiên ở vị trí `#1`!).*
3. Nếu chỉ còn `N` (`R` rỗng): gọi theo **Luật 1** từ nhóm **`N`**, đặt `prefer_returned_next ← true` *(để ngay khi có người quay lại từ P2/P3, người quay lại được chèn lên vị trí `#1`!).*

#### Cam kết bằng số cho D2 (vừa công bằng cho người quay lại, vừa bảo vệ người mới chờ lâu):
1. **Công bằng cho người quay lại (`R`)**:
   - Người quay lại đầu tiên (`A`) **KHÔNG bao giờ** bị đẩy xuống cuối hàng sau 10 người mới.
   - Nếu lượt gọi Phòng 1 gần nhất là người mới (hoặc đầu phiên) ⇒ `prefer_returned_next = true` ⇒ **`A` đứng ngay vị trí `#1`** (chờ `0` lượt).
   - Ngay cả trường hợp vừa gọi một người quay lại khác ngay trước đó (`prefer_returned_next = false`) ⇒ **`A` đứng vị trí `#2`** (chờ tối đa `1` lượt).
   - Tổng quát, nếu có $r$ người quay lại khác đang chờ trước `A`, `A` đứng chậm nhất ở vị trí **$2r + 2$** — **độc lập hoàn toàn với số lượng người mới đang chờ** (dù có 10 hay 100 người mới).
2. **Chống bỏ đói người mới (`N`) ngay cả khi dòng quay lại là vô hạn (D2 Lượt 2)**:
   - Trong mọi cửa sổ 2 lượt gọi liên tiếp tại Phòng 1 khi cả `R` và `N` còn người, **luôn có đúng 1 lượt cho nhóm Mới `N`**.
   - Người mới đứng đầu nhóm `N` (`M1`): chờ **tối đa 1 lượt** (được gọi chậm nhất ở **lượt thứ 2**).
   - Người mới thứ $k$ trong nhóm `N` (`Mk`): chờ **tối đa $2k - 1$ lượt** (được gọi chậm nhất ở **lượt thứ $2k$**).
   - Cụ thể với 2 người mới (`M1, M2`) ở **D2 Lượt 2** giữa dòng quay lại liên tục 3 phút: **`M1` chắc chắn được gọi chậm nhất ở lượt thứ 2**, **`M2` chắc chắn được gọi chậm nhất ở lượt thứ 4**!

---

### 2.3. Chứng minh toán học kết hợp cả 2 luật (Cận trên tuyệt đối — Starvation-Free Proof)

Khi **cả 3 làn `R`, `H`, `V` đều liên tục có vô hạn bệnh nhân**, dãy gọi của Phòng 1 tuần hoàn nghiêm ngặt theo **chu kỳ 6 lượt**:

```text
Lượt:   1      2      3      4      5      6    |  7      8      ...
Làn :   R  ->  H  ->  R  ->  H  ->  R  ->  V    |  R  ->  H  ->  ...
Tỷ lệ:  3 Quay lại (50%) : 2 Có hẹn (33.3%) : 1 Vãng lai (16.7%)
```

| Nhóm bệnh nhân | Vị trí tối đa của người đầu làn | Số lượt chờ tối đa (cận trên chặt) | Công thức cho người thứ $k$ trong làn |
| --- | --- | --- | --- |
| **Quay lại (`R`)** | `#1` hoặc `#2` | **1 lượt** | Gọi ở lượt $\le 2k$ |
| **Mới đứng đầu `N`** (D2 Lượt 2) | `#1` hoặc `#2` | **1 lượt** | Gọi ở lượt $\le 2k$ |
| **Vãng lai (`V`) khi `R = ∅`** (D1 Lượt 2) | `#1`..`#3` | **2 lượt** | Gọi ở lượt $\le 3k$ |
| **Vãng lai (`V`) khi cả `R` và `H` vô hạn** | `#1`..`#6` | **5 lượt** | Gọi ở lượt $\le 6k$ |

> **Tính chất bất biến hiển thị — gọi số (Projection-Call Consistency):**
> Danh sách hàng chờ hiển thị trên màn hình (vị trí `#1, #2, ..., #N`) được tạo bằng cách chạy lặp chính hàm chọn `QueueSchedulerRules.SelectNextForRoom1` (không thay đổi con trỏ thật). Vì vậy:
> - **Bệnh nhân ở vị trí `#1` trên màn hình LUÔN LÀ bệnh nhân được gọi tiếp theo khi bấm `CALL_NEXT`.**
> - **Mọi vị trí và con trỏ (`prefer_returned_next`, `consecutive_appointed_called`, `queue_entered_seq`) đều lưu bền vững trong SQLite**, nên sau khi tắt cứng máy chủ bằng Task Manager (D4) và khởi động lại, thứ tự hàng chờ và vị trí đứng khớp **100%** như trước lúc tắt.

---

### 2.4. Khung giải thích trực tiếp trước giảng viên (Yêu cầu bắt buộc của D2)

Khi giảng viên hỏi tại chỗ ở kịch bản **D2**: *"Vì sao luật của nhóm vừa công bằng với người quay lại vừa không bỏ qua người mới chờ lâu?"*, thành viên F2 trình bày ngắn gọn 3 ý sau:
1. **Không xếp cuối hàng (công bằng với người quay lại):** Nếu đẩy người vừa đo thính lực xong xuống cuối hàng sau 10 người mới, họ phải chờ đủ 2 lần dù đã đến khám từ sớm. Với luật **1 Quay lại : 1 Mới**, người quay lại được chèn ngay vào làn ưu tiên `R` và đứng **vị trí `#1` (hoặc tối đa `#2`)**, chỉ chờ tối đa **1 lượt**, độc lập với việc có bao nhiêu người mới vừa đăng ký.
2. **Không đẩy lên đầu hàng tuyệt đối (bảo vệ người mới):** Nếu cứ có người quay lại là luôn gọi trước vô điều kiện, khi tạo dòng quay lại liên tục 3 phút thì 2 bệnh nhân mới sẽ bị đẩy lùi vô hạn (starvation). Với luật **1 Quay lại : 1 Mới**, sau mỗi 1 bệnh nhân quay lại được gọi, con trỏ `prefer_returned_next` tự động lật sang `false`, **bắt buộc** lượt tiếp theo phải gọi 1 bệnh nhân mới — nên người mới thứ nhất chỉ chờ tối đa **1 lượt** (gọi ở lượt $\le 2$) và người mới thứ hai gọi ở lượt $\le 4$.
3. **Kết hợp với Luật 1 (`2 Có hẹn : 1 Vãng lai`):** Ngay cả khi có cả dòng quay lại vô hạn lẫn dòng Có hẹn vô hạn, chu kỳ 6 lượt `R → H → R → H → R → V` đảm bảo người Vãng lai vẫn có cận trên chặt **chờ tối đa 5 lượt** (gọi ở lượt $\le 6$). **Không một nhóm nào bị bỏ sót hay chờ vô hạn.**

---

## 3. Bảng ví dụ tính tay để đối chiếu trực tiếp khi demo D1 & D2

### Bảng 1 — D1 Lượt 1: Đăng ký xen kẽ 3 Có hẹn + 3 Vãng lai

**Đầu vào đăng ký (xen kẽ):**
1. `BN-01` (Có hẹn) → `STT #1`, mã **`H-001`**
2. `BN-02` (Vãng lai) → `STT #2`, mã **`V-001`**
3. `BN-03` (Có hẹn) → `STT #3`, mã **`H-002`**
4. `BN-04` (Vãng lai) → `STT #4`, mã **`V-002`**
5. `BN-05` (Có hẹn) → `STT #5`, mã **`H-003`**
6. `BN-06` (Vãng lai) → `STT #6`, mã **`V-003`**

**Trạng thái ban đầu:** `R = []`, `H = [H-001, H-002, H-003]`, `V = [V-001, V-002, V-003]`, `c = 0`.

| Lượt gọi | `c` trước khi gọi | Làn `H` còn lại | Làn `V` còn lại | Bệnh nhân được gọi | Mã số | `c` sau khi gọi | Lý do chọn theo Luật 1 |
| :---: | :---: | :--- | :--- | :--- | :---: | :---: | :--- |
| **1** | `0` | `H-001, H-002, H-003` | `V-001, V-002, V-003` | **`BN-01`** | **`H-001`** | `1` | `c = 0 < 2` → gọi Có hẹn (1/2) |
| **2** | `1` | `H-002, H-003` | `V-001, V-002, V-003` | **`BN-03`** | **`H-002`** | `2` | `c = 1 < 2` → gọi Có hẹn (2/2) |
| **3** | `2` | `H-003` | `V-001, V-002, V-003` | **`BN-02`** | **`V-001`** | `0` | `c = 2` (đủ 2 Có hẹn) → gọi Vãng lai |
| **4** | `0` | `H-003` | `V-002, V-003` | **`BN-05`** | **`H-003`** | `1` | `c = 0 < 2` → gọi Có hẹn (1/2) |
| **5** | `1` | *(rỗng)* | `V-002, V-003` | **`BN-04`** | **`V-002`** | `0` | Làn `H` rỗng → gọi Vãng lai |
| **6** | `0` | *(rỗng)* | `V-003` | **`BN-06`** | **`V-003`** | `0` | Làn `H` rỗng → gọi Vãng lai |

**Kết quả đối chiếu từng người một:** `H-001 → H-002 → V-001 → H-003 → V-002 → V-003`.

---

### Bảng 2 — D1 Lượt 2: Đăng ký liên tục 10 Có hẹn + 2 Vãng lai đứng chờ

**Trạng thái ban đầu:** `R = []`, `H = [H1..H10]`, `V = [V1, V2]`, `c = 0`.

| Lượt gọi | `c` trước | Bệnh nhân được gọi | `c` sau | Ghi chú cam kết |
| :---: | :---: | :---: | :---: | :--- |
| **1** | `0` | `H1` | `1` | Có hẹn 1/2 |
| **2** | `1` | `H2` | `2` | Có hẹn 2/2 |
| **3** | `2` | **`V1`** | `0` | **Vãng lai #1 được gọi ở lượt 3 (chỉ chờ 2 lượt ≤ 2)!** |
| **4** | `0` | `H3` | `1` | Có hẹn 1/2 |
| **5** | `1` | `H4` | `2` | Có hẹn 2/2 |
| **6** | `2` | **`V2`** | `0` | **Vãng lai #2 được gọi ở lượt 6 (chỉ chờ 5 lượt ≤ 5)!** |
| **7** | `0` | `H5` | `1` | Làn `V` đã hết |
| **8** | `1` | `H6` | `2` | Làn `V` đã hết |
| **9..12** | `2` | `H7, H8, H9, H10` | `2` | Chặn trần `c = 2` (sẵn sàng gọi Vãng lai mới ngay) |

---

### Bảng 3 — D2 Lượt 1: Bệnh nhân A đo thính lực xong quay lại Phòng 1 khi có 10 bệnh nhân mới

**Diễn biến:**
1. Bệnh nhân `A` vào khám Phòng 1 (`CALL_NEXT("PHONG_1")` chọn `A` từ nhóm Mới ⇒ `prefer_returned_next = true`).
2. Bác sĩ Phòng 1 chỉ định `A` sang Phòng 2 đo thính lực (`ORDER_PARACLINICAL(A, PHONG_2)` ⇒ `CHO_PHONG_2`).
3. 10 bệnh nhân mới đăng ký vào Phòng 1: `N1, N2, ..., N10` (giả sử đều là Có hẹn `H1..H10` hoặc xen kẽ `H/V`).
4. Phòng 2 hoàn tất đo thính lực cho `A` (`COMPLETE_ROOM(A, PHONG_2)` ⇒ `DA_QUAY_LAI_P1`, vào làn `R = [A]`).

**Vị trí hiển thị ngay trên màn hình hàng chờ Phòng 1 (`GET_QUEUE_SNAPSHOT` / `GET_PATIENT_POSITION`):**

| Vị trí đứng (`PositionInQueue`) | Bệnh nhân | Trạng thái | Làn | Giải thích |
| :---: | :--- | :--- | :---: | :--- |
| **`#1`** | **`A`** | `DA_QUAY_LAI_P1` | `RETURNED` | `prefer_returned_next = true` → **A đứng vị trí #1** (thay vì `#11`) |
| **`#2`** | `N1` | `CHO_PHONG_1` | `APPOINTED`/`WALK_IN` | Sau khi gọi `A`, `prefer_returned_next` lật sang `false` → gọi `N1` |
| **`#3`..`#11`** | `N2..N10` | `CHO_PHONG_1` | `APPOINTED`/`WALK_IN` | Xếp tiếp theo đúng Luật 1 (`2H : 1V`) |

*(Lưu ý: Nếu ngay trước khi `A` quay lại, bác sĩ vừa gọi một bệnh nhân quay lại khác `Z` làm `prefer_returned_next = false`, thì màn hình hiển thị `#1 N1`, **`#2 A`**, `#3 N2..#11 N10` — `A` vẫn chỉ chờ đúng 1 lượt.)*

---

### Bảng 4 — D2 Lượt 2: Dòng quay lại liên tục 3 phút trong khi 2 người mới `M1, M2` đứng chờ

**Tình huống xấu nhất:** `prefer_returned_next = true`, dòng quay lại `R1, R2, R3, R4, ...` đổ về liên tục, 2 bệnh nhân mới `M1, M2` đứng đầu nhóm `N`.

| Lượt gọi | `prefer_returned_next` trước | Làn được chọn | Bệnh nhân được gọi | `prefer_returned_next` sau | Đối chiếu cam kết |
| :---: | :---: | :---: | :---: | :---: | :--- |
| **1** | `true` | `R` | `R1` | `false` | Gọi người quay lại |
| **2** | `false` | `N` | **`M1`** | `true` | **Người mới #1 gọi ở lượt 2 (chờ tối đa 1 lượt)!** |
| **3** | `true` | `R` | `R2` | `false` | Gọi người quay lại |
| **4** | `false` | `N` | **`M2`** | `true` | **Người mới #2 gọi ở lượt 4 (chờ tối đa 3 lượt)!** |
| **5** | `true` | `R` | `R3` | `false` | Tiếp tục luân phiên 1:1 không bỏ đói ai |

---

## 4. Máy trạng thái (Finite State Machine) & Quy tắc điều hướng (D3, D7)

### 4.1. Sơ đồ chuyển trạng thái hợp lệ (6 trạng thái hoạt động + `HOAN_TAT`)

```mermaid
stateDiagram-v2
    [*] --> CHO_PHONG_1 : REGISTER_PATIENT (không có chỉ định treo)
    [*] --> CHO_PHONG_2 : REGISTER_PATIENT (chỉ định treo PHONG_2 - D3)
    [*] --> CHO_PHONG_3 : REGISTER_PATIENT (chỉ định treo PHONG_3 - D3)

    CHO_PHONG_1 --> DANG_KHAM_P1 : CALL_NEXT(PHONG_1) [Luật 1 & Luật 2]
    DA_QUAY_LAI_P1 --> DANG_KHAM_P1 : CALL_NEXT(PHONG_1) [Luật 2: 1R:1N]

    DANG_KHAM_P1 --> CHO_PHONG_2 : ORDER_PARACLINICAL(PHONG_2) [!HasDoneAudiometry]
    DANG_KHAM_P1 --> CHO_PHONG_3 : ORDER_PARACLINICAL(PHONG_3) [!HasDoneEndoscopy]
    DANG_KHAM_P1 --> CHO_QUAY_THUOC : ISSUE_PRESCRIPTION [lưu toa + chỉ định tái khám]

    CHO_PHONG_2 --> DA_QUAY_LAI_P1 : COMPLETE_ROOM(PHONG_2) [HasDoneAudiometry=true]
    CHO_PHONG_3 --> DA_QUAY_LAI_P1 : COMPLETE_ROOM(PHONG_3) [HasDoneEndoscopy=true]

    CHO_QUAY_THUOC --> HOAN_TAT : DISPENSE_MEDICINE [HasPrescription=true - D7]
    HOAN_TAT --> [*]
```

### 4.2. Bảng luật từ chối & điều hướng đặc biệt (D3 & D7)

| Kịch bản | Tình huống | Hành vi bắt buộc của Server | `ErrorCode` |
| --- | --- | --- | --- |
| **D3 — Đường đi tắt** | Bệnh nhân B đăng ký khi bảng `PendingOrders` có chỉ định treo `PHONG_3` (từ toa thuốc lần trước) | Tự động xếp thẳng vào **`CHO_PHONG_3`** (bỏ qua Phòng 1), gắn `active_pending_order_id`, trả `routingReason` rõ ràng. Khi P3 xong → `DA_QUAY_LAI_P1` + đánh dấu `HasDoneEndoscopy = true` & `PendingOrders.status = COMPLETED`. | *(Thành công)* |
| **D3 — Từ chối chỉ định trùng** | Bác sĩ P1 yêu cầu `ORDER_PARACLINICAL(PHONG_2)` cho bệnh nhân đã có `HasDoneAudiometry == true` trong cùng lượt khám (hoặc `PHONG_3` khi `HasDoneEndoscopy == true`) | **Từ chối kèm lý do tiếng Việt rõ ràng**, KHÔNG bỏ qua im lặng, giữ nguyên trạng thái `DANG_KHAM_P1`. | `DUPLICATE_ORDER` |
| **D7 — Từ chối phát thuốc khi chưa có toa** | Quầy thuốc gọi `DISPENSE_MEDICINE` cho bệnh nhân đang ở `CHO_PHONG_1` (hoặc bất kỳ trạng thái nào chưa có toa thuốc) | **Từ chối kèm lý do rõ ràng** (nêu rõ tên, STT, trạng thái hiện tại, chưa có toa từ bác sĩ P1). | `NO_PRESCRIPTION` |
| **D7 — Phát thuốc lặp lại** | Quầy thuốc gọi `DISPENSE_MEDICINE` cho bệnh nhân đã ở trạng thái `HOAN_TAT` | **Từ chối** vì đã phát thuốc trước đó. | `ALREADY_DISPENSED` |
| **Chuyển trạng thái sai** | Gọi sai phòng, kê toa khi không ở `DANG_KHAM_P1`, hoàn tất P2 khi không ở `CHO_PHONG_2`, thao tác lên `HOAN_TAT` | **Từ chối** kèm trạng thái hiện tại và trạng thái yêu cầu. | `INVALID_STATE_TRANSITION` / `INVALID_ROOM` |
| **D7 — Kiểm định không kẹt trạng thái** | `GET_SESSION_SUMMARY` cuối buổi | Kiểm chứng mọi bệnh nhân thuộc 1 trong 7 `PatientStatus` hợp lệ, `SumOfStatusCounts == TotalRegistrations`, `InvalidStateCount == 0`, mọi trạng thái chưa kết thúc đều có đường ra về `HOAN_TAT` (`DeadlockedVisitIds = []`). | *(Báo cáo kiểm định)* |

---

## 5. Hợp đồng TCP Actions / Events / ErrorCodes bổ sung bởi F2 (cho F3, F4, F5)

Tất cả lệnh ghi đều yêu cầu `clientRequestId` (UUID) để đảm bảo **Idempotency (D5)** và chạy trong **1 giao dịch SQLite (WAL + `synchronous = FULL`)** để đảm bảo **Crash Recovery (D4)**.

| Action (`ProtocolActions`) | Payload chính | Kết quả / Broadcast Event |
| --- | --- | --- |
| `REGISTER_PATIENT` *(mở rộng)* | `{ patientCode, fullName, hasAppointment, pendingOrderRoom? }` | Trả thêm `ticketCode` (`H-001`/`V-001`), `positionInQueue`, `routingReason`. Tự kiểm tra `PendingOrders` (D3). Broadcast `PATIENT_REGISTERED`. |
| `CALL_NEXT` *(thay stub F1)* | `{ roomName: "PHONG_1" \| "PHONG_2" \| "PHONG_3" \| "PHONG_4" }` | P1 dùng Luật 1+2 và lưu `SchedulerState` bền vững; P2/P3/P4 dùng FIFO. Trả `CallNextResult` (kèm `selectionReason`, `schedulerState`). Broadcast `NEXT_CALLED`. |
| `GET_QUEUE_SNAPSHOT` | `null` | Trả `QueueSnapshotResult`: đầy đủ danh sách 4 phòng kèm `positionInQueue` (1-based), `lane`, `statusDisplay` và `schedulerState`. |
| `GET_PATIENT_POSITION` | `{ visitId?, patientCode? }` | Trả `PatientPositionResult`: vị trí đứng chính xác `#k / N` và chuỗi giải thích (D2). |
| `ORDER_PARACLINICAL` | `{ visitId, targetRoom: "PHONG_2" \| "PHONG_3", notes? }` | Chuyển `DANG_KHAM_P1 → CHO_PHONG_2/3` hoặc trả lỗi `DUPLICATE_ORDER` (D3). Broadcast `PATIENT_STATUS_CHANGED`. |
| `COMPLETE_ROOM` | `{ visitId, roomName: "PHONG_2" \| "PHONG_3", resultSummary?, fileId? }` | Đánh dấu đã đo thính lực / nội soi, chuyển sang `DA_QUAY_LAI_P1`, trả `positionInNewQueue` tại Phòng 1 (D2/D3). Broadcast `PATIENT_STATUS_CHANGED`. |
| `ISSUE_PRESCRIPTION` | `{ visitId, diagnosis, medications, notes?, followUpOrderRoom?, followUpDate? }` | Lưu `Prescriptions`, tạo `PendingOrders` nếu có `followUpOrderRoom`, chuyển `DANG_KHAM_P1 → CHO_QUAY_THUOC` (*"Mời đến lấy thuốc"*). Broadcast `PATIENT_STATUS_CHANGED` + `PRESCRIPTION_ISSUED`. |
| `DISPENSE_MEDICINE` | `{ visitId, pharmacistNote? }` | Kiểm tra có toa thuốc (nếu không → `NO_PRESCRIPTION`), chuyển `CHO_QUAY_THUOC → HOAN_TAT`. Broadcast `PATIENT_STATUS_CHANGED` + `MEDICINE_DISPENSED`. |
| `CREATE_PENDING_ORDER` | `{ patientCode, targetRoom: "PHONG_2" \| "PHONG_3", followUpDate?, sourceVisitId?, notes? }` | Tạo chỉ định treo cho lần khám kế tiếp (hỗ trợ dựng dữ liệu demo D3). |
| `GET_SESSION_SUMMARY` | `null` | Trả `SessionSummaryResult` kiểm chứng tổng kết cuối buổi D7. |
