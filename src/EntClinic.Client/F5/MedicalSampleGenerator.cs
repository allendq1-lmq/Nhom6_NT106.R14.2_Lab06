using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace EntClinic.Client.F5;

public static class MedicalSampleGenerator
{
    public static string SampleFolder => Path.Combine(AppContext.BaseDirectory, "SampleMedicalFiles");

    public static (string AudiogramPath, string EndoscopyPath) EnsureDefaultSamples()
    {
        Directory.CreateDirectory(SampleFolder);
        string audioPath = Path.Combine(SampleFolder, "audiogram_mau_ent.png");
        string endoPath = Path.Combine(SampleFolder, "endoscopy_mau_3_5MB.bmp");

        if (!File.Exists(audioPath))
        {
            GenerateAudiogramSample(audioPath, "BN_MAU", "Mẫu đo thính lực chuẩn ENT", "V_MAU");
        }

        if (!File.Exists(endoPath) || new FileInfo(endoPath).Length < 2L * 1024 * 1024)
        {
            GenerateEndoscopySampleBmp(endoPath, "BN_MAU", "Mẫu nội soi ENT (>= 2MB)", "V_MAU");
        }

        return (audioPath, endoPath);
    }

    public static void GenerateAudiogramSample(string outputPath, string patientCode, string fullName, string visitId)
    {
        const int w = 1000, h = 720;
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);

        using var titleFont = new Font("Segoe UI", 16, FontStyle.Bold);
        using var subFont = new Font("Segoe UI", 10, FontStyle.Regular);
        using var smallFont = new Font("Segoe UI", 9, FontStyle.Regular);
        using var boldSmall = new Font("Segoe UI", 9, FontStyle.Bold);

        g.DrawString("THÍNH LỰC ĐỒ ĐƠN ÂM (PURE-TONE AUDIOGRAM)", titleFont, Brushes.MidnightBlue, 36, 20);
        g.DrawString($"Mã BN: {patientCode}   |   Họ tên: {fullName}   |   Visit: {visitId}   |   {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            subFont, Brushes.DimGray, 36, 54);
        g.DrawString("MẪU KIỂM THỬ HỆ THỐNG (KHÔNG PHẢI ẢNH BỆNH NHÂN THẬT)",
            boldSmall, Brushes.DarkOrange, 36, 76);

        int left = 110, top = 120, gridW = 790, gridH = 490;
        int[] freqs = [125, 250, 500, 1000, 2000, 4000, 8000];
        int[] dbs = [-10, 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120];

        float DbToY(float db) => top + ((db + 10f) / 130f) * gridH;
        float IdxToX(int idx) => left + (idx / (float)(freqs.Length - 1)) * gridW;

        using (var normalBrush = new SolidBrush(Color.FromArgb(232, 248, 238)))
            g.FillRectangle(normalBrush, left, DbToY(-10), gridW, DbToY(25) - DbToY(-10));
        using (var mildBrush = new SolidBrush(Color.FromArgb(255, 250, 224)))
            g.FillRectangle(mildBrush, left, DbToY(25), gridW, DbToY(40) - DbToY(25));
        using (var modBrush = new SolidBrush(Color.FromArgb(255, 236, 217)))
            g.FillRectangle(modBrush, left, DbToY(40), gridW, DbToY(70) - DbToY(40));
        using (var sevBrush = new SolidBrush(Color.FromArgb(253, 228, 228)))
            g.FillRectangle(sevBrush, left, DbToY(70), gridW, DbToY(120) - DbToY(70));

        using var gridPen = new Pen(Color.FromArgb(190, 200, 210), 1);
        using var borderPen = new Pen(Color.DarkSlateGray, 2);

        for (int i = 0; i < freqs.Length; i++)
        {
            float x = IdxToX(i);
            g.DrawLine(gridPen, x, top, x, top + gridH);
            string fLabel = freqs[i] >= 1000 ? $"{freqs[i] / 1000}k Hz" : $"{freqs[i]} Hz";
            g.DrawString(fLabel, boldSmall, Brushes.Black, x - 20, top - 22);
        }

        foreach (int db in dbs)
        {
            float y = DbToY(db);
            g.DrawLine(gridPen, left, y, left + gridW, y);
            g.DrawString($"{db,3} dB", smallFont, Brushes.Black, left - 58, y - 8);
        }

        g.DrawRectangle(borderPen, left, top, gridW, gridH);

        int[] rightEarDb = [15, 15, 10, 15, 20, 25, 20];
        int[] leftEarDb = [20, 20, 25, 30, 40, 45, 35];

        using var redPen = new Pen(Color.Crimson, 2.5f);
        using var bluePen = new Pen(Color.RoyalBlue, 2.5f);

        for (int i = 0; i < freqs.Length - 1; i++)
        {
            g.DrawLine(redPen, IdxToX(i), DbToY(rightEarDb[i]), IdxToX(i + 1), DbToY(rightEarDb[i + 1]));
            g.DrawLine(bluePen, IdxToX(i), DbToY(leftEarDb[i]), IdxToX(i + 1), DbToY(leftEarDb[i + 1]));
        }

        for (int i = 0; i < freqs.Length; i++)
        {
            float x = IdxToX(i);
            float yr = DbToY(rightEarDb[i]);
            float yl = DbToY(leftEarDb[i]);

            g.FillEllipse(Brushes.White, x - 7, yr - 7, 14, 14);
            g.DrawEllipse(redPen, x - 7, yr - 7, 14, 14);

            g.DrawLine(bluePen, x - 7, yl - 7, x + 7, yl + 7);
            g.DrawLine(bluePen, x - 7, yl + 7, x + 7, yl - 7);
        }

        g.DrawString("Ký hiệu:   O (Đỏ) = Tai phải (Đường khí)      X (Xanh) = Tai trái (Đường khí)",
            boldSmall, Brushes.Black, left, top + gridH + 20);
        g.DrawString("Nhận xét mẫu: Tai phải trong giới hạn bình thường; Tai trái giảm nhẹ vùng 2k-4k Hz.",
            subFont, Brushes.DarkSlateGray, left, top + gridH + 46);

        SaveImage(bmp, outputPath, outputPath.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
            ? ImageFormat.Bmp : ImageFormat.Png);
    }

    /// <summary>
    /// Sinh ảnh nội soi giả lập 1280x960 24-bit BMP (~3.686.454 bytes ≈ 3.51 MB, luôn &gt;= 2 MB cho Demo D6).
    /// </summary>
    public static void GenerateEndoscopySampleBmp(string outputPath, string patientCode, string fullName, string visitId)
    {
        const int w = 1280, h = 960;
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(14, 18, 22));

        int cx = w / 2, cy = h / 2, radius = 415;
        var lensRect = new Rectangle(cx - radius, cy - radius, radius * 2, radius * 2);

        using (var lensPath = new GraphicsPath())
        {
            lensPath.AddEllipse(lensRect);
            using var pgb = new PathGradientBrush(lensPath)
            {
                CenterPoint = new PointF(cx - 25, cy - 15),
                CenterColor = Color.FromArgb(242, 185, 165),
                SurroundColors = [Color.FromArgb(118, 42, 34)]
            };
            g.FillPath(pgb, lensPath);
            g.SetClip(lensPath);

            using (var innerOval = new GraphicsPath())
            {
                innerOval.AddEllipse(cx - 190, cy - 155, 380, 320);
                using var innerBrush = new PathGradientBrush(innerOval)
                {
                    CenterPoint = new PointF(cx + 30, cy + 40),
                    CenterColor = Color.FromArgb(236, 206, 198),
                    SurroundColors = [Color.FromArgb(196, 118, 102)]
                };
                g.FillPath(innerBrush, innerOval);
            }

            using var vesselPen = new Pen(Color.FromArgb(150, 178, 35, 35), 2.2f);
            var rnd = new Random(42);
            for (int i = 0; i < 18; i++)
            {
                double ang = i * (Math.PI * 2 / 18.0);
                float x1 = cx + (float)(Math.Cos(ang) * 390);
                float y1 = cy + (float)(Math.Sin(ang) * 390);
                float x2 = cx + (float)(Math.Cos(ang + 0.12) * (190 + rnd.Next(60)));
                float y2 = cy + (float)(Math.Sin(ang + 0.12) * (190 + rnd.Next(60)));
                float mx = (x1 + x2) / 2f + rnd.Next(-35, 35);
                float my = (y1 + y2) / 2f + rnd.Next(-35, 35);
                g.DrawBezier(vesselPen, x1, y1, mx, my, mx + 12, my - 10, x2, y2);
            }

            using (var reflexPath = new GraphicsPath())
            {
                reflexPath.AddPolygon([new Point(cx + 10, cy + 20), new Point(cx + 130, cy + 125), new Point(cx + 75, cy + 150)]);
                using var reflexBrush = new SolidBrush(Color.FromArgb(135, 255, 255, 240));
                g.FillPath(reflexBrush, reflexPath);
            }

            using var ringPen = new Pen(Color.FromArgb(200, 18, 12, 12), 18);
            g.DrawEllipse(ringPen, lensRect);
            g.ResetClip();
        }

        using var monoBold = new Font("Consolas", 14, FontStyle.Bold);
        using var monoReg = new Font("Consolas", 12, FontStyle.Regular);
        g.DrawString("PHONG 3 - NOI SOI TAI MUI HONG", monoBold, Brushes.Cyan, 24, 20);
        g.DrawString($"PATIENT : {patientCode} - {fullName}", monoReg, Brushes.WhiteSmoke, 24, 48);
        g.DrawString($"VISIT   : {visitId}", monoReg, Brushes.WhiteSmoke, 24, 72);
        g.DrawString($"TIME    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}", monoReg, Brushes.WhiteSmoke, 24, 96);

        g.DrawString("CAM: ENT-SCOPE 1280x960 24-BIT BMP", monoReg, Brushes.LightGray, w - 375, 24);
        g.DrawString("SIZE TARGET: 3.51 MB (DEMO D6)", monoReg, Brushes.LightGreen, w - 375, 48);

        g.DrawString("SYNTHETIC TEST SAMPLE - NOT REAL PATIENT IMAGE", monoBold, Brushes.Orange, 24, h - 46);
        g.DrawString("SHA-256 VERIFY", monoBold, Brushes.LimeGreen, w - 200, h - 46);

        SaveImage(bmp, outputPath, ImageFormat.Bmp);
    }

    private static void SaveImage(Bitmap bmp, string outputPath, ImageFormat format)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        bmp.Save(outputPath, format);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}