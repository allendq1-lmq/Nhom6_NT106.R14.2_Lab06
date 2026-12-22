-- ============================================================================
-- KICH BAN D4: KIEM CHUNG KHOI PHUC TRANG THAI & VI TRI HANG DOI SAU KHI TAT CUNG
-- Cach dung (sqlite3 CLI hoac DB Browser for SQLite):
--   sqlite3 ent_clinic.db < docs/sql/verify_d4_recovery.sql
-- Chay truoc khi kill Server (Task Manager) va chay lai ngay sau khi bat lai
-- de doi chieu 100% trang thai, so thu tu va vi tri dung.
-- ============================================================================

-- 1. Dem so benh nhan dang hoat dong theo tung trang thai (ky vong du 6 trang thai khi demo D4)
SELECT status, COUNT(*) AS so_luong
FROM QueueEntries
WHERE status != 'HOAN_TAT'
GROUP BY status
ORDER BY status;

-- 2. Danh sach chi tiet vi tri dung theo thu tu kham ben vung (khong duoc doi sau restart)
SELECT
    q.room_name,
    q.status,
    q.priority,
    q.sort_order,
    q.sequence,
    q.queue_number,
    q.visit_id,
    q.patient_code,
    p.full_name,
    CASE WHEN q.is_returned = 1 THEN 'QUAY_LAI_P1' ELSE 'MOI' END AS loai_luot,
    q.waiting_turns,
    q.updated_at_utc
FROM QueueEntries q
INNER JOIN Patients p ON p.patient_code = q.patient_code
WHERE q.status != 'HOAN_TAT'
ORDER BY q.room_name ASC, q.priority ASC, q.sort_order ASC, q.sequence ASC;

-- 3. Kiem tra tinh dong bo giua Visits va QueueEntries (ky vong 0 dong)
SELECT v.visit_id, v.queue_number, v.status AS visit_status, q.status AS queue_status
FROM Visits v
LEFT JOIN QueueEntries q ON q.visit_id = v.visit_id
WHERE q.visit_id IS NULL OR v.status != q.status OR v.queue_number != q.queue_number;
