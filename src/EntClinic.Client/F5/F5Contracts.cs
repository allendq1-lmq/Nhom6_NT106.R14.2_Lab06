using System;
using System.Collections.Generic;
using EntClinic.Protocol;

namespace EntClinic.Client.F5;

/// <summary>
/// Các action/event/mã lỗi đề xuất cho F2/F3/F5 (KHÔNG sửa trực tiếp EntClinic.Protocol để tránh conflict Git).
/// Khi nhóm thống nhất tên khác trên Server, chỉ cần đổi hằng số tại đây.
/// </summary>
public static class F5Actions
{
    public const string GetQueueSnapshot = "GET_QUEUE_SNAPSHOT";
    public const string CompleteRoom = "COMPLETE_ROOM";
    public const string DispenseMedicine = "DISPENSE_MEDICINE";
    public const string GetSummary = "GET_SUMMARY";
}

public static class F5Events
{
    public const string QueueUpdated = "QUEUE_UPDATED";
    public const string RoomCompleted = "ROOM_COMPLETED";
    public const string MedicineDispensed = "MEDICINE_DISPENSED";
}

public static class F5ErrorCodes
{
    public const string InvalidState = "INVALID_STATE";
    public const string NoPrescription = "NO_PRESCRIPTION";
    public const string EmptyQueue = "EMPTY_QUEUE";
    public const string AlreadyDispensed = "ALREADY_DISPENSED";
}

public static class PatientStatusExtensions
{
    public static bool IsValid(this PatientStatus status)
        => Enum.IsDefined(typeof(PatientStatus), status);

    public static string ToDisplayText(this PatientStatus status, bool isCalled = false) => status switch
    {
        PatientStatus.CHO_PHONG_1 => "Chờ Phòng 1",
        PatientStatus.DANG_KHAM_P1 => "Đang khám P1",
        PatientStatus.CHO_PHONG_2 => isCalled ? "Đang đo thính lực (P2)" : "Chờ Phòng 2 (Thính lực)",
        PatientStatus.CHO_PHONG_3 => isCalled ? "Đang nội soi (P3)" : "Chờ Phòng 3 (Nội soi)",
        PatientStatus.DA_QUAY_LAI_P1 => "Đã quay lại chờ P1",
        PatientStatus.CHO_QUAY_THUOC => isCalled ? "Đang gọi - Mời đến lấy thuốc" : "Mời đến lấy thuốc",
        PatientStatus.HOAN_TAT => "Hoàn tất",
        _ => $"KHÔNG HỢP LỆ ({status})"
    };
}

public sealed record CompleteRoomPayload(
    string RoomName,
    string VisitId,
    string? FileId = null,
    string? Description = null);

public sealed record DispenseMedicinePayload(string VisitId);

public sealed record F5MedicalRecordItem(
    string FileId,
    string VisitId,
    string RoomName,
    string FileCategory,
    string FileName,
    string RelativePath,
    long FileSize,
    string Sha256,
    string Description,
    DateTimeOffset UploadedAtUtc);

public sealed record F5PrescriptionItem(
    string PrescriptionId,
    string VisitId,
    string Diagnosis,
    List<string> Medications,
    string? FollowUpDate,
    string? NextVisitOrder, // NONE | AUDIOMETRY | ENDOSCOPY
    DateTimeOffset CreatedAtUtc);

public sealed record F5PatientItem(
    string VisitId,
    string PatientCode,
    string FullName,
    int QueueNumber,
    bool HasAppointment,
    PatientStatus Status,
    int SortOrder,
    bool IsCalled,
    string EntrySource, // DANG_KY_MOI | TU_P1 | CHI_DINH_CU_D3
    bool HasAudiometryDone,
    bool HasEndoscopyDone,
    F5PrescriptionItem? Prescription,
    List<F5MedicalRecordItem> Records,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset? CompletedAtUtc = null);

public sealed record F5SummaryReport(
    int TotalRegistered,
    int CountChoP1,
    int CountDangKhamP1,
    int CountChoP2,
    int CountChoP3,
    int CountQuayLaiP1,
    int CountChoQuayThuoc,
    int CountHoanTat,
    int StuckOrInvalidCount,
    int DuplicateQueueNumbers,
    bool IsConsistent);

public sealed record F5QueueSnapshot(
    List<F5PatientItem> Patients,
    F5SummaryReport Summary);

public sealed record CompleteRoomResult(
    string VisitId,
    string RoomName,
    PatientStatus NewStatus,
    int? PositionInP1Queue,
    string Message,
    F5PatientItem? Patient = null,
    List<F5PatientItem>? Patients = null,
    F5SummaryReport? Summary = null);

public sealed record DispenseMedicineResult(
    string VisitId,
    PatientStatus NewStatus,
    DateTimeOffset CompletedAtUtc,
    string Message,
    F5PatientItem? Patient = null,
    List<F5PatientItem>? Patients = null,
    F5SummaryReport? Summary = null);

public sealed record F5OpResult<T>(
    bool Ok,
    string? ErrorCode,
    string Message,
    T? Data = default,
    bool IsDuplicate = false);