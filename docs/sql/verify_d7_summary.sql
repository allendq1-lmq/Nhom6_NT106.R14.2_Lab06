-- ============================================================================
-- KICH BAN D7: TRUY VAN TONG KET CUOI BUOI & KIEM TRA KHONG KET TRANG THAI
-- Cach dung:
--   sqlite3 ent_clinic.db < docs/sql/verify_d7_summary.sql
-- Ky vong:
--   - Moi luot dang ky deu nam o 1 trong 7 trang thai hop le.
--   - Tong theo trang thai khop 100% voi tong luot dang ky.
--   - Khong co benh nhan ket o trang thai khong co duong ra.
-- ============================================================================

-- 1. Phan bo so luot kham theo tung trang thai hop le
SELECT status, COUNT(*) AS so_luong
FROM Visits
GROUP BY status
ORDER BY status;

-- 2. Doi soat tong so luot dang ky voi tong theo trang thai
SELECT
    (SELECT COUNT(*) FROM Registrations) AS tong_dang_ky,
    (SELECT COUNT(*) FROM Visits)        AS tong_visits,
    (SELECT COUNT(*) FROM Visits WHERE status = 'HOAN_TAT') AS da_hoan_tat,
    (SELECT COUNT(*) FROM Visits WHERE status != 'HOAN_TAT') AS con_trong_quy_trinh,
    (SELECT COUNT(*) FROM Prescriptions) AS tong_toa_thuoc,
    (SELECT COUNT(*) FROM Prescriptions WHERE dispensed = 1) AS toa_da_phat,
    (SELECT COUNT(*) FROM Prescriptions WHERE dispensed = 0) AS toa_chua_phat;

-- 3. Phat hien trang thai KHONG HOP LE (ky vong 0 dong)
SELECT visit_id, queue_number, patient_code, status
FROM Visits
WHERE status NOT IN (
    'CHO_PHONG_1',
    'DANG_KHAM_P1',
    'CHO_PHONG_2',
    'CHO_PHONG_3',
    'DA_QUAY_LAI_P1',
    'CHO_QUAY_THUOC',
    'HOAN_TAT'
);

-- 4. Phat hien benh nhan CHO_QUAY_THUOC nhung CHUA CO TOA THUOC (ky vong 0 dong)
SELECT v.visit_id, v.queue_number, v.patient_code, v.status
FROM Visits v
LEFT JOIN Prescriptions p ON p.visit_id = v.visit_id
WHERE v.status = 'CHO_QUAY_THUOC' AND p.prescription_id IS NULL;

-- 5. Phat hien benh nhan bi lech giua Visits va QueueEntries hoac thieu dong hang doi (ky vong 0 dong)
SELECT v.visit_id, v.queue_number, v.status AS visit_status, q.status AS queue_status
FROM Visits v
LEFT JOIN QueueEntries q ON q.visit_id = v.visit_id
WHERE v.status != 'HOAN_TAT'
  AND (q.visit_id IS NULL OR q.status != v.status);

-- 6. Kiem tra chi dinh treo cho lan tai kham tiep theo (phuc vu bao cao cuoi buoi D7)
SELECT o.order_id, o.patient_code, o.order_type, o.target_room, o.status, o.notes, p.follow_up_date
FROM PendingOrders o
LEFT JOIN Prescriptions p ON p.visit_id = o.visit_id
WHERE o.is_for_next_visit = 1 AND o.status = 'PENDING'
ORDER BY o.created_at_utc ASC;
