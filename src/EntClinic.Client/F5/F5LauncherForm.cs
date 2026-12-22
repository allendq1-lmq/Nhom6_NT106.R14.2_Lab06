using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace EntClinic.Client.F5;

public sealed class F5LauncherForm : Form
{
    private readonly TextBox _txtHost = new() { Text = "127.0.0.1" };
    private readonly NumericUpDown _numPort = new() { Minimum = 1024, Maximum = 65535, Value = 5000 };

    public F5LauncherForm(string defaultHost = "127.0.0.1", int defaultPort = 5000)
    {
        _txtHost.Text = defaultHost;
        _numPort.Value = Math.Clamp(defaultPort, 1024, 65535);

        Text = "ENT Clinic F5 Launcher — Phòng 2, 3, 4 + QA (Ngô Quốc Hưng - 25520632)";
        Size = new Size(760, 420);
        MinimumSize = new Size(680, 380);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScroll = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 132));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));

        var grpNet = new GroupBox { Text = "Địa chỉ EntClinic.Server (TCP thuần, mặc định cổng 5000)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var netLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Padding = new Padding(6) };
        netLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        netLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        netLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
        netLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        netLayout.Controls.Add(new Label { Text = "Server IP:", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        _txtHost.Dock = DockStyle.Fill;
        netLayout.Controls.Add(_txtHost, 1, 0);
        netLayout.Controls.Add(new Label { Text = "Port:", TextAlign = ContentAlignment.MiddleRight, Dock = DockStyle.Fill }, 2, 0);
        _numPort.Dock = DockStyle.Fill;
        netLayout.Controls.Add(_numPort, 3, 0);
        grpNet.Controls.Add(netLayout);
        root.Controls.Add(grpNet, 0, 0);

        var grpOpen = new GroupBox { Text = "Mở cửa sổ Client (mỗi cửa sổ là 1 socket NetClient riêng)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var openLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(6) };
        openLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        openLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        openLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        openLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        var bP2 = MakeBtn("Mở Phòng 2 (Đo thính lực)", Color.FromArgb(15, 76, 129));
        var bP3 = MakeBtn("Mở Phòng 3 (Nội soi D6)", Color.FromArgb(0, 96, 100));
        var bP4 = MakeBtn("Mở Phòng 4 (Quầy thuốc D7)", Color.FromArgb(46, 107, 52));
        var bAll = MakeBtn("Mở CẢ 3 CỬA SỔ CÙNG LÚC", Color.FromArgb(106, 27, 154));

        bP2.Click += (_, _) => OpenRoom(2, new Point(25, 25));
        bP3.Click += (_, _) => OpenRoom(3, new Point(75, 55));
        bP4.Click += (_, _) => OpenRoom(4, new Point(125, 85));
        bAll.Click += (_, _) =>
        {
            OpenRoom(2, new Point(20, 20));
            OpenRoom(3, new Point(70, 50));
            OpenRoom(4, new Point(120, 80));
        };

        openLayout.Controls.Add(bP2, 0, 0);
        openLayout.Controls.Add(bP3, 1, 0);
        openLayout.Controls.Add(bP4, 0, 1);
        openLayout.Controls.Add(bAll, 1, 1);
        grpOpen.Controls.Add(openLayout);
        root.Controls.Add(grpOpen, 0, 1);

        var grpQa = new GroupBox { Text = "Tiện ích QA D4 / D6 / D7", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var qaLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(6) };
        qaLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        qaLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var btnReset = new Button { Text = "Reset 20 BN mẫu cục bộ (6 trạng thái)", Dock = DockStyle.Fill };
        btnReset.Click += (_, _) =>
        {
            LocalDemoStore.Instance.ResetSeed();
            MessageBox.Show(this, "Đã nạp lại 20 BN mẫu ở đủ 6 trạng thái cho P2/P3/P4.", "QA D4", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        var btnSamples = new Button { Text = "Tạo & Mở thư mục ảnh mẫu >= 2MB", Dock = DockStyle.Fill };
        btnSamples.Click += (_, _) =>
        {
            MedicalSampleGenerator.EnsureDefaultSamples();
            Process.Start(new ProcessStartInfo("explorer.exe", MedicalSampleGenerator.SampleFolder) { UseShellExecute = true });
        };
        qaLayout.Controls.Add(btnReset, 0, 0);
        qaLayout.Controls.Add(btnSamples, 1, 0);
        grpQa.Controls.Add(qaLayout);
        root.Controls.Add(grpQa, 0, 2);

        Controls.Add(root);
        MedicalSampleGenerator.EnsureDefaultSamples();
    }

    private static Button MakeBtn(string text, Color bg) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        BackColor = bg,
        ForeColor = Color.White,
        FlatStyle = FlatStyle.Flat,
        TextAlign = ContentAlignment.MiddleCenter,
        Margin = new Padding(3),
        Font = new Font("Segoe UI", 9f, FontStyle.Bold)
    };

    private void OpenRoom(int room, Point location)
    {
        string host = _txtHost.Text.Trim();
        int port = (int)_numPort.Value;
        Form frm = room switch
        {
            2 => new Room2AudiometryForm(host, port),
            3 => new Room3EndoscopyForm(host, port),
            _ => new Room4PharmacyForm(host, port)
        };
        frm.Location = location;
        frm.Show();
    }
}