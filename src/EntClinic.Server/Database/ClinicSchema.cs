namespace EntClinic.Server.Database;

/// <summary>
/// Authoritative SQLite DDL schema for ENT Clinic (F3: Database Schema, Persistence &amp; Crash Recovery).
/// Preserves F1 tables (<c>IdempotencyLogs</c>, <c>Registrations</c>, <c>FileMetadata</c>) while adding
/// normalized clinical tables, durability constraints, and deterministic queue ordering indexes.
/// </summary>
public static class ClinicSchema
{
    public const string ConnectionPragmasSql = """
        PRAGMA foreign_keys = ON;
        PRAGMA synchronous = FULL;
        PRAGMA busy_timeout = 5000;
        """;

    public const string InitializeDatabaseSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA foreign_keys = ON;
        PRAGMA synchronous = FULL;

        -- ================================================================
        -- F1 compatibility tables (preserved unchanged for existing contract)
        -- ================================================================
        CREATE TABLE IF NOT EXISTS IdempotencyLogs (
            client_request_id TEXT PRIMARY KEY,
            action TEXT NOT NULL,
            response_json TEXT NOT NULL,
            created_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS Registrations (
            queue_number INTEGER NOT NULL UNIQUE,
            visit_id TEXT NOT NULL UNIQUE,
            patient_code TEXT NOT NULL,
            full_name TEXT NOT NULL,
            has_appointment INTEGER NOT NULL,
            status TEXT NOT NULL,
            pending_order_room TEXT NULL,
            registered_at_utc TEXT NOT NULL
        );

        -- Intentionally omits strict FK to Visits so standalone chunk upload tests
        -- (and direct file transfers) remain supported.
        CREATE TABLE IF NOT EXISTS FileMetadata (
            file_id TEXT PRIMARY KEY,
            request_id TEXT NOT NULL UNIQUE,
            visit_id TEXT NOT NULL,
            file_name TEXT NOT NULL,
            file_category TEXT NOT NULL,
            relative_path TEXT NOT NULL,
            file_size INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            uploaded_at_utc TEXT NOT NULL
        );

        -- ================================================================
        -- F3 core clinical schema
        -- ================================================================
        CREATE TABLE IF NOT EXISTS Patients (
            patient_code TEXT PRIMARY KEY,
            full_name TEXT NOT NULL,
            date_of_birth TEXT NULL,
            phone TEXT NULL,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS Visits (
            visit_id TEXT PRIMARY KEY,
            queue_number INTEGER NOT NULL UNIQUE,
            patient_code TEXT NOT NULL,
            has_appointment INTEGER NOT NULL CHECK (has_appointment IN (0, 1)),
            status TEXT NOT NULL CHECK (status IN (
                'CHO_PHONG_1',
                'DANG_KHAM_P1',
                'CHO_PHONG_2',
                'CHO_PHONG_3',
                'DA_QUAY_LAI_P1',
                'CHO_QUAY_THUOC',
                'HOAN_TAT'
            )),
            pending_order_room TEXT NULL,
            registered_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            completed_at_utc TEXT NULL,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT
        );

        CREATE TABLE IF NOT EXISTS QueueEntries (
            entry_id TEXT PRIMARY KEY,
            visit_id TEXT NOT NULL UNIQUE,
            queue_number INTEGER NOT NULL UNIQUE,
            patient_code TEXT NOT NULL,
            room_name TEXT NOT NULL,
            status TEXT NOT NULL CHECK (status IN (
                'CHO_PHONG_1',
                'DANG_KHAM_P1',
                'CHO_PHONG_2',
                'CHO_PHONG_3',
                'DA_QUAY_LAI_P1',
                'CHO_QUAY_THUOC',
                'HOAN_TAT'
            )),
            priority INTEGER NOT NULL DEFAULT 0,
            sort_order REAL NOT NULL,
            sequence INTEGER NOT NULL UNIQUE,
            is_returned INTEGER NOT NULL DEFAULT 0 CHECK (is_returned IN (0, 1)),
            waiting_turns INTEGER NOT NULL DEFAULT 0 CHECK (waiting_turns >= 0),
            enqueued_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            FOREIGN KEY (visit_id) REFERENCES Visits(visit_id) ON DELETE CASCADE,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT
        );

        CREATE TABLE IF NOT EXISTS PendingOrders (
            order_id TEXT PRIMARY KEY,
            visit_id TEXT NOT NULL,
            patient_code TEXT NOT NULL,
            order_type TEXT NOT NULL CHECK (order_type IN ('ENDOSCOPY', 'AUDIOMETRY')),
            target_room TEXT NOT NULL CHECK (target_room IN ('PHONG_2', 'PHONG_3')),
            status TEXT NOT NULL CHECK (status IN ('PENDING', 'IN_PROGRESS', 'COMPLETED', 'CANCELLED')),
            is_for_next_visit INTEGER NOT NULL DEFAULT 0 CHECK (is_for_next_visit IN (0, 1)),
            completed_in_visit_id TEXT NULL,
            notes TEXT NULL,
            created_at_utc TEXT NOT NULL,
            completed_at_utc TEXT NULL,
            FOREIGN KEY (visit_id) REFERENCES Visits(visit_id) ON DELETE CASCADE,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT,
            FOREIGN KEY (completed_in_visit_id) REFERENCES Visits(visit_id) ON DELETE SET NULL
        );

        -- D3 safeguard: forbid duplicate non-cancelled diagnostic orders of the same type within one visit
        -- (covers PENDING, IN_PROGRESS, and already COMPLETED orders in the same visit).
        CREATE UNIQUE INDEX IF NOT EXISTS UX_PendingOrders_SameVisit
            ON PendingOrders (visit_id, order_type)
            WHERE is_for_next_visit = 0 AND status != 'CANCELLED';

        CREATE TABLE IF NOT EXISTS Prescriptions (
            prescription_id TEXT PRIMARY KEY,
            visit_id TEXT NOT NULL UNIQUE,
            patient_code TEXT NOT NULL,
            diagnosis TEXT NOT NULL,
            medications_json TEXT NOT NULL DEFAULT '[]',
            notes TEXT NULL,
            follow_up_date TEXT NULL,
            dispensed INTEGER NOT NULL DEFAULT 0 CHECK (dispensed IN (0, 1)),
            dispensed_at_utc TEXT NULL,
            created_at_utc TEXT NOT NULL,
            FOREIGN KEY (visit_id) REFERENCES Visits(visit_id) ON DELETE CASCADE,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT
        );

        CREATE TABLE IF NOT EXISTS EndoscopyResults (
            result_id TEXT PRIMARY KEY,
            visit_id TEXT NOT NULL,
            patient_code TEXT NOT NULL,
            file_id TEXT NULL,
            file_path TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            performed_at_utc TEXT NOT NULL,
            FOREIGN KEY (visit_id) REFERENCES Visits(visit_id) ON DELETE CASCADE,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT,
            FOREIGN KEY (file_id) REFERENCES FileMetadata(file_id) ON DELETE SET NULL
        );

        CREATE TABLE IF NOT EXISTS AudiometryResults (
            result_id TEXT PRIMARY KEY,
            visit_id TEXT NOT NULL,
            patient_code TEXT NOT NULL,
            file_id TEXT NULL,
            file_path TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            performed_at_utc TEXT NOT NULL,
            FOREIGN KEY (visit_id) REFERENCES Visits(visit_id) ON DELETE CASCADE,
            FOREIGN KEY (patient_code) REFERENCES Patients(patient_code) ON DELETE RESTRICT,
            FOREIGN KEY (file_id) REFERENCES FileMetadata(file_id) ON DELETE SET NULL
        );

        -- ================================================================
        -- Indexes for crash recovery (D4), history lookup (D6), and audit (D7)
        -- ================================================================
        CREATE INDEX IF NOT EXISTS IX_Visits_PatientCode_RegisteredAt
            ON Visits (patient_code, registered_at_utc);

        CREATE INDEX IF NOT EXISTS IX_Visits_Status
            ON Visits (status);

        CREATE INDEX IF NOT EXISTS IX_QueueEntries_Room_Order
            ON QueueEntries (room_name, status, priority, sort_order, sequence);

        CREATE INDEX IF NOT EXISTS IX_PendingOrders_Patient_Status
            ON PendingOrders (patient_code, is_for_next_visit, status);

        CREATE INDEX IF NOT EXISTS IX_EndoscopyResults_Patient_PerformedAt
            ON EndoscopyResults (patient_code, performed_at_utc);

        CREATE INDEX IF NOT EXISTS IX_AudiometryResults_Patient_PerformedAt
            ON AudiometryResults (patient_code, performed_at_utc);
        """;
}
