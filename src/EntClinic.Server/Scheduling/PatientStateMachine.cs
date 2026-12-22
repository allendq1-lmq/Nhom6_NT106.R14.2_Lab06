using EntClinic.Protocol;

namespace EntClinic.Server.Scheduling;

/// <summary>
/// Finite State Machine governing all 7 patient states for ENT Clinic (De B):
/// <see cref="PatientStatus.CHO_PHONG_1"/>, <see cref="PatientStatus.DANG_KHAM_P1"/>,
/// <see cref="PatientStatus.CHO_PHONG_2"/>, <see cref="PatientStatus.CHO_PHONG_3"/>,
/// <see cref="PatientStatus.DA_QUAY_LAI_P1"/>, <see cref="PatientStatus.CHO_QUAY_THUOC"/>,
/// and <see cref="PatientStatus.HOAN_TAT"/>.
/// Enforces clinical routing (D3), duplicate paraclinical order rejection (D3),
/// and pharmacy prescription gating (D7).
/// </summary>
public static class PatientStateMachine
{
    private static readonly IReadOnlyDictionary<PatientStatus, PatientStatus[]> AllowedTransitionMap =
        new Dictionary<PatientStatus, PatientStatus[]>
        {
            [PatientStatus.CHO_PHONG_1] = [PatientStatus.DANG_KHAM_P1],
            [PatientStatus.DA_QUAY_LAI_P1] = [PatientStatus.DANG_KHAM_P1],
            [PatientStatus.DANG_KHAM_P1] = [PatientStatus.CHO_PHONG_2, PatientStatus.CHO_PHONG_3, PatientStatus.CHO_QUAY_THUOC],
            [PatientStatus.CHO_PHONG_2] = [PatientStatus.DA_QUAY_LAI_P1],
            [PatientStatus.CHO_PHONG_3] = [PatientStatus.DA_QUAY_LAI_P1],
            [PatientStatus.CHO_QUAY_THUOC] = [PatientStatus.HOAN_TAT],
            [PatientStatus.HOAN_TAT] = []
        };

    public static IReadOnlyList<PatientStatus> AllValidStates { get; } =
    [
        PatientStatus.CHO_PHONG_1,
        PatientStatus.DANG_KHAM_P1,
        PatientStatus.CHO_PHONG_2,
        PatientStatus.CHO_PHONG_3,
        PatientStatus.DA_QUAY_LAI_P1,
        PatientStatus.CHO_QUAY_THUOC,
        PatientStatus.HOAN_TAT
    ];

    public static IReadOnlyList<PatientStatus> GetAllowedNextStates(PatientStatus status) =>
        AllowedTransitionMap.TryGetValue(status, out PatientStatus[]? next) ? next : [];

    public static bool IsTransitionAllowed(PatientStatus from, PatientStatus to) =>
        AllowedTransitionMap.TryGetValue(from, out PatientStatus[]? next) && Array.IndexOf(next, to) >= 0;

    /// <summary>
    /// Determines initial status upon registration (D3):
    /// If the patient has a pending paraclinical order from a previous visit (or explicit pending room),
    /// route directly to Room 2 or Room 3, bypassing Room 1. Otherwise enter Room 1 queue.
    /// </summary>
    public static (PatientStatus InitialStatus, string? CanonicalPendingRoom, string RoutingReason) DetermineInitialRouting(
        string? pendingOrderRoom,
        bool fromPreviousVisitOrder)
    {
        string? canonical = ClinicRooms.Normalize(pendingOrderRoom);
        return canonical switch
        {
            ClinicRooms.Room2 => (
                PatientStatus.CHO_PHONG_2,
                ClinicRooms.Room2,
                fromPreviousVisitOrder
                    ? "Vào thẳng Phòng 2 (Đo thính lực) do còn chỉ định treo từ lần khám trước (bỏ qua Phòng 1)."
                    : "Vào thẳng Phòng 2 (Đo thính lực) theo chỉ định trước khám (bỏ qua Phòng 1)."),

            ClinicRooms.Room3 => (
                PatientStatus.CHO_PHONG_3,
                ClinicRooms.Room3,
                fromPreviousVisitOrder
                    ? "Vào thẳng Phòng 3 (Nội soi) do còn chỉ định treo từ lần khám trước (bỏ qua Phòng 1)."
                    : "Vào thẳng Phòng 3 (Nội soi) theo chỉ định trước khám (bỏ qua Phòng 1)."),

            _ => (
                PatientStatus.CHO_PHONG_1,
                null,
                "Không có chỉ định treo — xếp vào hàng chờ Phòng 1.")
        };
    }

    public static StateTransitionDecision ValidateCallIntoRoom1(ScheduledVisit visit)
    {
        ArgumentNullException.ThrowIfNull(visit);

        if (visit.Status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
        {
            return StateTransitionDecision.Allow(
                PatientStatus.DANG_KHAM_P1,
                $"Chuyển bệnh nhân {visit.FullName} ({visit.TicketCode}) sang trạng thái đang khám Phòng 1.");
        }

        return StateTransitionDecision.Deny(
            ProtocolErrorCodes.InvalidStateTransition,
            $"Không thể gọi bệnh nhân {visit.FullName} vào Phòng 1 vì trạng thái hiện tại là {visit.Status} ({PatientStatusMetadata.GetDisplayName(visit.Status)}).");
    }

    /// <summary>
    /// Validates a Room 1 doctor ordering Audiometry (Room 2) or Endoscopy (Room 3).
    /// Explicitly rejects duplicate orders within the same visit with a clear explanation (D3).
    /// </summary>
    public static StateTransitionDecision ValidateOrderParaclinical(ScheduledVisit visit, string? rawTargetRoom)
    {
        ArgumentNullException.ThrowIfNull(visit);

        string? canonicalRoom = ClinicRooms.Normalize(rawTargetRoom);
        if (!ClinicRooms.IsParaclinicalRoom(canonicalRoom))
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidRoom,
                $"Phòng chỉ định cận lâm sàng không hợp lệ: '{rawTargetRoom}'. Chỉ chấp nhận PHONG_2 (Đo thính lực) hoặc PHONG_3 (Nội soi).");
        }

        if (visit.Status == PatientStatus.HOAN_TAT)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidStateTransition,
                $"Từ chối chỉ định: lượt khám {visit.VisitId} của bệnh nhân {visit.FullName} đã hoàn tất (HOAN_TAT).");
        }

        if (visit.Status != PatientStatus.DANG_KHAM_P1)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidStateTransition,
                $"Từ chối chỉ định {ClinicRooms.GetDisplayName(canonicalRoom)}: bệnh nhân {visit.FullName} hiện không đang khám tại Phòng 1 (trạng thái hiện tại: {visit.Status} - {PatientStatusMetadata.GetDisplayName(visit.Status)}).");
        }

        if (canonicalRoom == ClinicRooms.Room2)
        {
            if (visit.HasDoneAudiometry)
            {
                return StateTransitionDecision.Deny(
                    ProtocolErrorCodes.DuplicateOrder,
                    $"Từ chối chỉ định đo thính lực (Phòng 2): bệnh nhân {visit.FullName} ({visit.VisitId}) đã hoàn thành đo thính lực trong lần khám này — không được chỉ định trùng lần thứ hai.");
            }

            return StateTransitionDecision.Allow(
                PatientStatus.CHO_PHONG_2,
                $"Đã chỉ định đo thính lực (Phòng 2) cho bệnh nhân {visit.FullName} ({visit.TicketCode}).");
        }

        if (visit.HasDoneEndoscopy)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.DuplicateOrder,
                $"Từ chối chỉ định nội soi (Phòng 3): bệnh nhân {visit.FullName} ({visit.VisitId}) đã hoàn thành nội soi trong lần khám này — không được chỉ định trùng lần thứ hai.");
        }

        return StateTransitionDecision.Allow(
            PatientStatus.CHO_PHONG_3,
            $"Đã chỉ định nội soi (Phòng 3) cho bệnh nhân {visit.FullName} ({visit.TicketCode}).");
    }

    /// <summary>
    /// Validates completion of Room 2 (Audiometry) or Room 3 (Endoscopy), transitioning the patient
    /// back into Room 1's returning lane (<see cref="PatientStatus.DA_QUAY_LAI_P1"/>) (D2 &amp; D3).
    /// </summary>
    public static StateTransitionDecision ValidateCompleteParaclinicalRoom(ScheduledVisit visit, string? rawRoomName)
    {
        ArgumentNullException.ThrowIfNull(visit);

        string? canonicalRoom = ClinicRooms.Normalize(rawRoomName);
        if (!ClinicRooms.IsParaclinicalRoom(canonicalRoom))
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidRoom,
                $"Phòng hoàn tất cận lâm sàng không hợp lệ: '{rawRoomName}'. Chỉ chấp nhận PHONG_2 hoặc PHONG_3.");
        }

        PatientStatus requiredStatus = canonicalRoom == ClinicRooms.Room2
            ? PatientStatus.CHO_PHONG_2
            : PatientStatus.CHO_PHONG_3;

        if (visit.Status != requiredStatus)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidStateTransition,
                $"Không thể đánh dấu hoàn tất tại {ClinicRooms.GetDisplayName(canonicalRoom)}: bệnh nhân {visit.FullName} hiện ở trạng thái {visit.Status} (yêu cầu: {requiredStatus}).");
        }

        string serviceName = canonicalRoom == ClinicRooms.Room2 ? "đo thính lực (Phòng 2)" : "nội soi (Phòng 3)";
        return StateTransitionDecision.Allow(
            PatientStatus.DA_QUAY_LAI_P1,
            $"Bệnh nhân {visit.FullName} ({visit.TicketCode}) đã hoàn tất {serviceName} và quay lại hàng chờ Phòng 1.");
    }

    /// <summary>
    /// Validates Room 1 issuing a prescription (optionally with a follow-up paraclinical order for the next visit),
    /// transitioning the patient to <see cref="PatientStatus.CHO_QUAY_THUOC"/> ("Mời đến lấy thuốc") (D7).
    /// </summary>
    public static StateTransitionDecision ValidateIssuePrescription(ScheduledVisit visit, string? rawFollowUpOrderRoom)
    {
        ArgumentNullException.ThrowIfNull(visit);

        if (!string.IsNullOrWhiteSpace(rawFollowUpOrderRoom))
        {
            string? canonicalFollowUp = ClinicRooms.Normalize(rawFollowUpOrderRoom);
            if (!ClinicRooms.IsParaclinicalRoom(canonicalFollowUp))
            {
                return StateTransitionDecision.Deny(
                    ProtocolErrorCodes.InvalidRoom,
                    $"Chỉ định tái khám không hợp lệ: '{rawFollowUpOrderRoom}'. Chỉ chấp nhận PHONG_2 (Đo thính lực), PHONG_3 (Nội soi) hoặc để trống.");
            }
        }

        if (visit.HasPrescription)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.DuplicatePrescription,
                $"Từ chối kê toa: bệnh nhân {visit.FullName} ({visit.VisitId}) đã được kê toa thuốc trong lượt khám này.");
        }

        if (visit.Status != PatientStatus.DANG_KHAM_P1)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidStateTransition,
                $"Từ chối kê toa: chỉ có thể kê toa khi bệnh nhân đang khám tại Phòng 1 (DANG_KHAM_P1), hiện tại là {visit.Status} ({PatientStatusMetadata.GetDisplayName(visit.Status)}).");
        }

        return StateTransitionDecision.Allow(
            PatientStatus.CHO_QUAY_THUOC,
            $"Đã kê toa thuốc cho bệnh nhân {visit.FullName} ({visit.TicketCode}) — chuyển sang trạng thái mời đến lấy thuốc (CHO_QUAY_THUOC).");
    }

    /// <summary>
    /// Validates Pharmacy (Room 4) dispensing medication (D7).
    /// Explicitly rejects dispensing for any patient who does not have a prescription or is not waiting at Pharmacy.
    /// </summary>
    public static StateTransitionDecision ValidateDispenseMedicine(ScheduledVisit visit)
    {
        ArgumentNullException.ThrowIfNull(visit);

        if (visit.Status == PatientStatus.HOAN_TAT)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.AlreadyDispensed,
                $"Từ chối phát thuốc: bệnh nhân {visit.FullName} ({visit.VisitId}) đã được phát thuốc và hoàn tất lượt khám trước đó.");
        }

        if (!visit.HasPrescription)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.NoPrescription,
                $"Từ chối phát thuốc: bệnh nhân {visit.FullName} (STT #{visit.QueueNumber}, mã {visit.TicketCode}, trạng thái: {visit.Status} - {PatientStatusMetadata.GetDisplayName(visit.Status)}) chưa có toa thuốc của bác sĩ Phòng 1.");
        }

        if (visit.Status != PatientStatus.CHO_QUAY_THUOC)
        {
            return StateTransitionDecision.Deny(
                ProtocolErrorCodes.InvalidStateTransition,
                $"Từ chối phát thuốc: bệnh nhân {visit.FullName} hiện không ở trạng thái chờ Quầy thuốc (trạng thái hiện tại: {visit.Status}).");
        }

        return StateTransitionDecision.Allow(
            PatientStatus.HOAN_TAT,
            $"Quầy thuốc đã phát thuốc cho bệnh nhân {visit.FullName} ({visit.TicketCode}) — lượt khám hoàn tất (HOAN_TAT).");
    }

    /// <summary>
    /// Checks whether a persisted visit is in an invalid or deadlocked state (D7 consistency invariant).
    /// Every non-terminal state must have at least one valid outgoing transition, and CHO_QUAY_THUOC requires a prescription.
    /// </summary>
    public static bool IsDeadlocked(ScheduledVisit visit)
    {
        ArgumentNullException.ThrowIfNull(visit);

        if (!Enum.IsDefined(visit.Status))
        {
            return true;
        }

        if (visit.Status == PatientStatus.HOAN_TAT)
        {
            return false;
        }

        if (visit.Status == PatientStatus.CHO_QUAY_THUOC && !visit.HasPrescription)
        {
            return true;
        }

        return GetAllowedNextStates(visit.Status).Count == 0;
    }
}
