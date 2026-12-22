using System.Globalization;
using System.Text.Json;
using EntClinic.Protocol;
using Microsoft.Data.Sqlite;

namespace EntClinic.Server;

/// <summary>
/// SQLite-backed implementation of <see cref="IClinicRepository"/>.
/// Uses WAL mode, UNIQUE constraints, and serialized write transactions for D5 exactly-once semantics.
/// </summary>
public sealed class SqliteClinicRepository : IClinicRepository, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public SqliteClinicRepository(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        _connectionString = builder.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            const string sql = """
                PRAGMA journal_mode = WAL;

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
                """;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<(RegisterPatientResult Result, bool IsDuplicate)> RegisterPatientIdempotentAsync(
        string clientRequestId,
        RegisterPatientPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // 1. Check idempotency cache inside the transaction.
            await using (SqliteCommand lookupCmd = conn.CreateCommand())
            {
                lookupCmd.Transaction = tx;
                lookupCmd.CommandText = "SELECT response_json FROM IdempotencyLogs WHERE client_request_id = $id LIMIT 1;";
                lookupCmd.Parameters.AddWithValue("$id", clientRequestId);
                object? existingObj = await lookupCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (existingObj is string existingJson)
                {
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    RegisterPatientResult cached = JsonSerializer.Deserialize<RegisterPatientResult>(existingJson, FrameCodec.JsonOptions)
                        ?? throw new InvalidDataException("Cached idempotency payload could not be deserialized.");
                    return (cached, true);
                }
            }

            // 2. Allocate the next unique queue number monotonically.
            int nextQueueNumber;
            await using (SqliteCommand maxCmd = conn.CreateCommand())
            {
                maxCmd.Transaction = tx;
                maxCmd.CommandText = "SELECT COALESCE(MAX(queue_number), 0) + 1 FROM Registrations;";
                nextQueueNumber = Convert.ToInt32(await maxCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            PatientStatus initialStatus = payload.PendingOrderRoom?.ToUpperInvariant() switch
            {
                "PHONG_2" or "P2" => PatientStatus.CHO_PHONG_2,
                "PHONG_3" or "P3" => PatientStatus.CHO_PHONG_3,
                _ => PatientStatus.CHO_PHONG_1
            };

            var now = DateTimeOffset.UtcNow;
            var result = new RegisterPatientResult(
                QueueNumber: nextQueueNumber,
                VisitId: $"V-{now:yyyyMMdd}-{nextQueueNumber:D4}",
                PatientCode: payload.PatientCode.Trim(),
                FullName: payload.FullName.Trim(),
                HasAppointment: payload.HasAppointment,
                Status: initialStatus,
                RegisteredAtUtc: now);

            await using (SqliteCommand insertReg = conn.CreateCommand())
            {
                insertReg.Transaction = tx;
                insertReg.CommandText = """
                    INSERT INTO Registrations
                        (queue_number, visit_id, patient_code, full_name, has_appointment, status, pending_order_room, registered_at_utc)
                    VALUES
                        ($queueNumber, $visitId, $patientCode, $fullName, $hasAppointment, $status, $pendingOrderRoom, $registeredAtUtc);
                    """;
                insertReg.Parameters.AddWithValue("$queueNumber", result.QueueNumber);
                insertReg.Parameters.AddWithValue("$visitId", result.VisitId);
                insertReg.Parameters.AddWithValue("$patientCode", result.PatientCode);
                insertReg.Parameters.AddWithValue("$fullName", result.FullName);
                insertReg.Parameters.AddWithValue("$hasAppointment", result.HasAppointment ? 1 : 0);
                insertReg.Parameters.AddWithValue("$status", result.Status.ToString());
                insertReg.Parameters.AddWithValue("$pendingOrderRoom", (object?)payload.PendingOrderRoom ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$registeredAtUtc", result.RegisteredAtUtc.ToString("O"));
                await insertReg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            string responseJson = JsonSerializer.Serialize(result, FrameCodec.JsonOptions);
            await using (SqliteCommand insertIdem = conn.CreateCommand())
            {
                insertIdem.Transaction = tx;
                insertIdem.CommandText = """
                    INSERT INTO IdempotencyLogs (client_request_id, action, response_json, created_at_utc)
                    VALUES ($id, $action, $json, $createdAt);
                    """;
                insertIdem.Parameters.AddWithValue("$id", clientRequestId);
                insertIdem.Parameters.AddWithValue("$action", ProtocolActions.RegisterPatient);
                insertIdem.Parameters.AddWithValue("$json", responseJson);
                insertIdem.Parameters.AddWithValue("$createdAt", now.ToString("O"));
                await insertIdem.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (result, false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<string?> GetIdempotencyResponseJsonAsync(string clientRequestId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT response_json FROM IdempotencyLogs WHERE client_request_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", clientRequestId);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    public async Task SaveFileMetadataAsync(FileUploadResult metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO FileMetadata
                    (file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc)
                VALUES
                    ($fileId, $requestId, $visitId, $fileName, $fileCategory, $relativePath, $fileSize, $sha256, $uploadedAtUtc)
                ON CONFLICT(request_id) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$fileId", metadata.FileId);
            cmd.Parameters.AddWithValue("$requestId", metadata.RequestId);
            cmd.Parameters.AddWithValue("$visitId", metadata.VisitId);
            cmd.Parameters.AddWithValue("$fileName", metadata.FileName);
            cmd.Parameters.AddWithValue("$fileCategory", metadata.FileCategory);
            cmd.Parameters.AddWithValue("$relativePath", metadata.RelativePath);
            cmd.Parameters.AddWithValue("$fileSize", metadata.FileSize);
            cmd.Parameters.AddWithValue("$sha256", metadata.Sha256);
            cmd.Parameters.AddWithValue("$uploadedAtUtc", metadata.UploadedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<FileUploadResult?> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc
            FROM FileMetadata
            WHERE file_id = $fileId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$fileId", fileId);
        return await ReadFileMetadataAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileUploadResult?> GetFileMetadataByRequestIdAsync(string requestId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc
            FROM FileMetadata
            WHERE request_id = $requestId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$requestId", requestId);
        return await ReadFileMetadataAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<FileUploadResult?> ReadFileMetadataAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new FileUploadResult(
            FileId: reader.GetString(0),
            RequestId: reader.GetString(1),
            VisitId: reader.GetString(2),
            FileName: reader.GetString(3),
            FileCategory: reader.GetString(4),
            RelativePath: reader.GetString(5),
            FileSize: reader.GetInt64(6),
            Sha256: reader.GetString(7),
            UploadedAtUtc: DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    public async Task<int> CountRegistrationsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Registrations;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeLock.Dispose();
    }
}
