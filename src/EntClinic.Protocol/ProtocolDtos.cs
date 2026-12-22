using System.Text.Json;

namespace EntClinic.Protocol;

/// <summary>Standard command action names sent inside <see cref="CommandRequest"/>.</summary>
public static class ProtocolActions
{
    public const string Ping = "PING";
    public const string RegisterPatient = "REGISTER_PATIENT";
    public const string CallNext = "CALL_NEXT";
    public const string BroadcastMessage = "BROADCAST_MESSAGE";
    public const string GetFileMetadata = "GET_FILE_METADATA";

    // F2 Queue Scheduling, State Machine & Clinical Routing actions
    public const string GetQueueSnapshot = "GET_QUEUE_SNAPSHOT";
    public const string GetPatientPosition = "GET_PATIENT_POSITION";
    public const string OrderParaclinical = "ORDER_PARACLINICAL";
    public const string CompleteRoom = "COMPLETE_ROOM";
    public const string IssuePrescription = "ISSUE_PRESCRIPTION";
    public const string DispenseMedicine = "DISPENSE_MEDICINE";
    public const string CreatePendingOrder = "CREATE_PENDING_ORDER";
    public const string GetSessionSummary = "GET_SESSION_SUMMARY";
}

/// <summary>Standard event names pushed inside <see cref="ServerEvent"/>.</summary>
public static class ProtocolEvents
{
    public const string PatientRegistered = "PATIENT_REGISTERED";
    public const string NextCalled = "NEXT_CALLED";
    public const string FileUploaded = "FILE_UPLOADED";
    public const string SystemNotice = "SYSTEM_NOTICE";

    // F2 real-time state & queue broadcast events
    public const string PatientStatusChanged = "PATIENT_STATUS_CHANGED";
    public const string QueueUpdated = "QUEUE_UPDATED";
    public const string PrescriptionIssued = "PRESCRIPTION_ISSUED";
    public const string MedicineDispensed = "MEDICINE_DISPENSED";
}

/// <summary>Standard error codes returned inside <see cref="CommandResponse.ErrorCode"/>.</summary>
public static class ProtocolErrorCodes
{
    public const string BadRequest = "BAD_REQUEST";
    public const string UnknownAction = "UNKNOWN_ACTION";
    public const string MissingRequestId = "MISSING_REQUEST_ID";
    public const string ChecksumMismatch = "CHECKSUM_MISMATCH";
    public const string FileTransferError = "FILE_TRANSFER_ERROR";
    public const string NotFound = "NOT_FOUND";
    public const string InternalError = "INTERNAL_ERROR";

    // F2 domain validation & state machine error codes
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string DuplicateOrder = "DUPLICATE_ORDER";
    public const string NoPrescription = "NO_PRESCRIPTION";
    public const string AlreadyDispensed = "ALREADY_DISPENSED";
    public const string DuplicatePrescription = "DUPLICATE_PRESCRIPTION";
    public const string InvalidRoom = "INVALID_ROOM";
}

/// <summary>Patient states shared across F2, F3, F4 and F5 for ENT Clinic (De B).</summary>
public enum PatientStatus
{
    CHO_PHONG_1,
    DANG_KHAM_P1,
    CHO_PHONG_2,
    CHO_PHONG_3,
    DA_QUAY_LAI_P1,
    CHO_QUAY_THUOC,
    HOAN_TAT
}

/// <summary>JSON envelope for <see cref="MsgType.Command"/> (0x01).</summary>
public sealed record CommandRequest(
    string ClientRequestId,
    string Action,
    string ClientId,
    JsonElement? Data = null);

/// <summary>JSON envelope for <see cref="MsgType.Response"/> (0x02).</summary>
public sealed record CommandResponse(
    string ClientRequestId,
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    JsonElement? Data = null,
    bool IsDuplicate = false);

/// <summary>JSON envelope for <see cref="MsgType.Event"/> (0x03).</summary>
public sealed record ServerEvent(
    string EventType,
    DateTimeOffset TimestampUtc,
    JsonElement? Data = null);

/// <summary>Request payload for <see cref="ProtocolActions.RegisterPatient"/>.</summary>
public sealed record RegisterPatientPayload(
    string PatientCode,
    string FullName,
    bool HasAppointment,
    string? PendingOrderRoom = null);

/// <summary>Response payload for <see cref="ProtocolActions.RegisterPatient"/>.</summary>
public sealed record RegisterPatientResult(
    int QueueNumber,
    string VisitId,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    PatientStatus Status,
    DateTimeOffset RegisteredAtUtc,
    string TicketCode = "",
    int PositionInQueue = 0,
    string? RoutingReason = null);

/// <summary>Request payload for <see cref="ProtocolActions.CallNext"/>.</summary>
public sealed record CallNextPayload(string RoomName);

/// <summary>Response payload returned when a file upload finishes assembling and passes SHA-256 verification.</summary>
public sealed record FileUploadResult(
    string FileId,
    string RequestId,
    string VisitId,
    string FileName,
    string FileCategory,
    string RelativePath,
    long FileSize,
    string Sha256,
    DateTimeOffset UploadedAtUtc);

/// <summary>Response payload for partial chunk reception acknowledgment.</summary>
public sealed record ChunkAckResult(
    string RequestId,
    int ChunkIndex,
    int TotalChunks,
    bool Completed,
    FileUploadResult? File = null);
