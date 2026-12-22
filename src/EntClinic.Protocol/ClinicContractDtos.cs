namespace EntClinic.Protocol;

/// <summary>Extended workflow action names shared between F2, F3, F4, and F5.</summary>
public static class ClinicActions
{
    public const string GetClinicState = "GET_CLINIC_STATE";
    public const string SearchPatients = "SEARCH_PATIENTS";
    public const string GetPatientHistory = "GET_PATIENT_HISTORY";
    public const string OrderDiagnostic = "ORDER_DIAGNOSTIC";
    public const string CreatePrescription = "CREATE_PRESCRIPTION";
    public const string DownloadFileChunk = "DOWNLOAD_FILE_CHUNK";
}

/// <summary>Extended server broadcast event names for live queue synchronization.</summary>
public static class ClinicEvents
{
    public const string QueueUpdated = "QUEUE_UPDATED";
    public const string PatientStatusChanged = "PATIENT_STATUS_CHANGED";
}

public sealed record QueueItemDto(
    int QueueNumber,
    string VisitId,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    bool IsReturned,
    PatientStatus Status,
    int QueuePosition,
    string? RoomName = null,
    string? StatusDisplay = null,
    DateTimeOffset RegisteredAtUtc = default);

public sealed record ClinicStateResult(
    List<QueueItemDto> AllPatients,
    List<QueueItemDto> Room1Queue,
    List<QueueItemDto> Room2Queue,
    List<QueueItemDto> Room3Queue,
    List<QueueItemDto> PharmacyQueue,
    QueueItemDto? CurrentRoom1Patient);

public sealed record SearchPatientsPayload(string Query);

public sealed record PatientSummaryDto(
    string PatientCode,
    string FullName,
    string? Phone = null,
    string? PendingOrderRoom = null,
    string? PendingOrderNote = null);

public sealed record SearchPatientsResult(List<PatientSummaryDto> Patients);

public sealed record GetPatientHistoryPayload(string PatientCode, string? VisitId = null);

public sealed record DiagnosticRecordDto(
    string VisitId,
    string Category,
    string? FileId,
    string? FileName,
    string? Description,
    string? Sha256,
    DateTimeOffset PerformedAtUtc);

public sealed record PrescriptionRecordDto(
    string VisitId,
    string Medications,
    string? NextVisitOrderRoom,
    DateTime? FollowUpDate,
    DateTimeOffset CreatedAtUtc);

public sealed record PatientHistoryResult(
    string PatientCode,
    string FullName,
    bool HasDoneAudiometryInCurrentVisit,
    bool HasDoneEndoscopyInCurrentVisit,
    List<DiagnosticRecordDto> CurrentVisitResults,
    List<DiagnosticRecordDto> PastEndoscopies,
    List<DiagnosticRecordDto> PastAudiometries,
    List<PrescriptionRecordDto> PastPrescriptions);

/// <summary>Request to order a diagnostic room ("PHONG_2" or "PHONG_3") during an exam.</summary>
public sealed record OrderDiagnosticPayload(string VisitId, string TargetRoom, string? Note = null);

/// <summary>Request to issue a prescription and move the visit to pharmacy.</summary>
public sealed record CreatePrescriptionPayload(
    string VisitId,
    string Medications,
    string? NextVisitOrderRoom = null,
    DateTime? FollowUpDate = null);

public sealed record DownloadFileChunkPayload(string FileId, int ChunkIndex);

public sealed record DownloadFileChunkResult(
    string FileId,
    string FileName,
    int ChunkIndex,
    int TotalChunks,
    long TotalSize,
    string Sha256,
    string DataBase64);

public sealed record DownloadedFile(string FileId, string FileName, byte[] Bytes, string Sha256);
