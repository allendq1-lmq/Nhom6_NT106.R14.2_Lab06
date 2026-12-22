using EntClinic.Protocol;

namespace EntClinic.Client;

/// <summary>
/// Shared UI formatting and safe thread-marshaling helpers for WinForms windows (F4 &amp; F5).
/// </summary>
internal static class UiHelpers
{
    public static void SafeUiInvoke(Control control, Action action)
    {
        if (control.IsDisposed || !control.IsHandleCreated)
        {
            return;
        }

        try
        {
            control.BeginInvoke(() =>
            {
                if (!control.IsDisposed)
                {
                    action();
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    public static string FormatStatus(PatientStatus status, string? customDisplay = null)
    {
        if (!string.IsNullOrWhiteSpace(customDisplay))
        {
            return customDisplay;
        }

        return status switch
        {
            PatientStatus.CHO_PHONG_1 => "Chờ phòng 1",
            PatientStatus.DANG_KHAM_P1 => "Đang khám P1",
            PatientStatus.CHO_PHONG_2 => "Chờ phòng 2 (Thính lực)",
            PatientStatus.CHO_PHONG_3 => "Chờ phòng 3 (Nội soi)",
            PatientStatus.DA_QUAY_LAI_P1 => "Đã quay lại P1",
            PatientStatus.CHO_QUAY_THUOC => "Mời đến lấy thuốc (Quầy thuốc)",
            PatientStatus.HOAN_TAT => "Hoàn tất",
            _ => status.ToString()
        };
    }

    public static string FormatCategory(bool hasAppointment, bool isReturned) =>
        isReturned ? "Quay lại P1" : (hasAppointment ? "Có hẹn" : "Vãng lai");

    public static Bitmap DecodeBitmapCopy(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var img = Image.FromStream(ms);
        return new Bitmap(img);
    }
}
