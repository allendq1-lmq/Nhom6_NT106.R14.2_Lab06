-- ============================================================================
-- KICH BAN D5: KIEM CHUNG DUNG MOT LAN (IDEMPOTENCY) & KHONG TRUNG SO THU TU
-- Cach dung:
--   sqlite3 ent_clinic.db < docs/sql/verify_d5_idempotency.sql
-- Chay TRUOC va SAU khi bam "Dang ky 10 benh nhan" tren 2 quay dong thoi
-- (ky vong tong tang dung +20 va khong co dong trung queue_number nao).
-- ============================================================================

-- 1. Tong so luot dang ky & doi chieu 4 bang dong bo
SELECT
    (SELECT COUNT(*) FROM Registrations)    AS tong_registrations,
    (SELECT COUNT(*) FROM Visits)           AS tong_visits,
    (SELECT COUNT(*) FROM QueueEntries)     AS tong_queue_entries,
    (SELECT COUNT(*) FROM IdempotencyLogs)  AS tong_idempotency_logs,
    (SELECT COALESCE(MAX(queue_number), 0) FROM Visits) AS stt_lon_nhat;

-- 2. Kiem tra trung so thu tu trong Visits (ky vong 0 dong)
SELECT queue_number, COUNT(*) AS so_lan_trung
FROM Visits
GROUP BY queue_number
HAVING COUNT(*) > 1;

-- 3. Kiem tra trung so thu tu trong QueueEntries (ky vong 0 dong)
SELECT queue_number, COUNT(*) AS so_lan_trung
FROM QueueEntries
GROUP BY queue_number
HAVING COUNT(*) > 1;

-- 4. Kiem tra tinh duy nhat cua khoa client_request_id trong IdempotencyLogs (ky vong 0 dong)
SELECT client_request_id, COUNT(*) AS so_lan_trung
FROM IdempotencyLogs
GROUP BY client_request_id
HAVING COUNT(*) > 1;

-- 5. Xem 20 luot dang ky gan nhat de doi chieu truc tiep khi demo
SELECT queue_number, visit_id, patient_code, has_appointment, status, registered_at_utc
FROM Visits
ORDER BY queue_number DESC
LIMIT 20;
