using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using EntClinic.Protocol;

namespace EntClinic.Client.F5;

public sealed class Room4PharmacyForm : Form
{
    private readonly F5ClinicGateway _gateway;
    private readonly Label _lblConn = new();
    private readonly Label _lblMode = new();
    private readonly DataGridView _dgvReady = new();
    private readonly DataGridView _dgvAll = new();
    private readonly TextBox _txtRxDetail = new();
    private readonly Label _lblSummary = new();
    private readonly ListBox _lstLog = new();
    private readonly Button _btnCall = new();
    private readonly Button _btnDispense = new();
    private readonly Button _btnTestRejectD7 = new();
    private readonly Button _btnRefreshSummary = new();

    private F5PatientItem? _activePatient;

    public Room4PharmacyForm(string host, int port)
    {
        Text = "PHÒNG 4 - QUẦY THUỐC & TỔNG KẾT QA D7 (F5 - Ngô Quốc Hưng)";
        Size = new Size(1180, 750);
        MinimumSize = new Size(820, 640);
        StartPosition = FormStartPosition.Manual;
        AutoScroll = true;

        _gateway = new F5ClinicGateway("P4", "ROOM-4-PHARMACY");
        BuildUi();
        WireEvents();
        Shown += async (_, _) => await _gateway.ConnectAsync(host, port);
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 30));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.FromArgb(46, 107, 52), Padding = new Padding(10, 0, 10, 0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
        header.Controls.Add(new Label
        {
            Text = "PHÒNG 4 — QUẦY THUỐC",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = false
        }, 0, 0);
        _lblMode.Text = "HÀNG CHỜ: ĐANG NẠP...";
        _lblMode.ForeColor = Color.Khaki;
        _lblMode.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
        _lblMode.Dock = DockStyle.Fill;
        _lblMode.TextAlign = ContentAlignment.MiddleCenter;
        header.Controls.Add(_lblMode, 1, 0);
        _lblConn.Text = "○ Đang kết nối...";
        _lblConn.ForeColor = Color.Gold;
        _lblConn.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
        _lblConn.Dock = DockStyle.Fill;
        _lblConn.TextAlign = ContentAlignment.MiddleRight;
        header.Controls.Add(_lblConn, 2, 0);
        root.Controls.Add(header, 0, 0);

        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));

        var tabs = new TabControl { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var tabReady = new TabPage("Mời đến lấy thuốc (CHO_QUAY_THUOC)");
        var tabAll = new TabPage("Toàn bộ BN (Test D7 phát nhầm)");

        var readyLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(4) };
        readyLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        readyLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _btnCall.Text = "Gọi số tiếp theo (Mời đến lấy thuốc)";
        _btnCall.Dock = DockStyle.Fill;
        _btnCall.BackColor = Color.FromArgb(46, 125, 50);
        _btnCall.ForeColor = Color.White;
        _btnCall.FlatStyle = FlatStyle.Flat;
        readyLayout.Controls.Add(_btnCall, 0, 0);
        SetupGrid(_dgvReady);
        readyLayout.Controls.Add(_dgvReady, 0, 1);
        tabReady.Controls.Add(readyLayout);

        var allLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(4) };
        allLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        allLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _btnTestRejectD7.Text = "THỬ PHÁT THUỐC cho BN đang chọn";
        _btnTestRejectD7.Dock = DockStyle.Fill;
        _btnTestRejectD7.TextAlign = ContentAlignment.MiddleCenter;
        _btnTestRejectD7.BackColor = Color.FromArgb(192, 57, 43);
        _btnTestRejectD7.ForeColor = Color.White;
        _btnTestRejectD7.FlatStyle = FlatStyle.Flat;
        allLayout.Controls.Add(_btnTestRejectD7, 0, 0);
        SetupGrid(_dgvAll);
        allLayout.Controls.Add(_dgvAll, 0, 1);
        tabAll.Controls.Add(allLayout);

        tabs.TabPages.Add(tabReady);
        tabs.TabPages.Add(tabAll);
        body.Controls.Add(tabs, 0, 0);

        var grpRx = new GroupBox { Text = "Chi tiết toa thuốc & Phát thuốc", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var rxLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(6) };
        rxLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rxLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        _txtRxDetail.Dock = DockStyle.Fill;
        _txtRxDetail.Multiline = true;
        _txtRxDetail.ReadOnly = true;
        _txtRxDetail.ScrollBars = ScrollBars.Vertical;
        _txtRxDetail.Font = new Font("Segoe UI", 9.8f);
        _txtRxDetail.Text = "Bấm 'Gọi số tiếp theo' để hiển thị toa thuốc chi tiết...";
        rxLayout.Controls.Add(_txtRxDetail, 0, 0);
        _btnDispense.Text = "Xác nhận PHÁT THUỐC & Hoàn tất lượt khám";
        _btnDispense.Dock = DockStyle.Fill;
        _btnDispense.BackColor = Color.FromArgb(27, 94, 32);
        _btnDispense.ForeColor = Color.White;
        _btnDispense.FlatStyle = FlatStyle.Flat;
        rxLayout.Controls.Add(_btnDispense, 0, 1);
        grpRx.Controls.Add(rxLayout);
        body.Controls.Add(grpRx, 1, 0);
        root.Controls.Add(body, 0, 1);

        var sumBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.FromArgb(238, 245, 238) };
        sumBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sumBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
        _lblSummary.Dock = DockStyle.Fill;
        _lblSummary.Font = new Font("Consolas", 8.8f, FontStyle.Bold);
        _lblSummary.TextAlign = ContentAlignment.MiddleLeft;
        _lblSummary.Padding = new Padding(8, 0, 0, 0);
        _lblSummary.Text = "Tổng kết D7: đang nạp...";
        _btnRefreshSummary.Text = "Cập nhật tổng kết";
        _btnRefreshSummary.Dock = DockStyle.Fill;
        sumBar.Controls.Add(_lblSummary, 0, 0);
        sumBar.Controls.Add(_btnRefreshSummary, 1, 0);
        root.Controls.Add(sumBar, 0, 2);

        var grpLog = new GroupBox { Text = "Nhật ký phát thuốc, lỗi từ chối D7 & Broadcast", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9, FontStyle.Bold) };
        _lstLog.Dock = DockStyle.Fill;
        _lstLog.Font = new Font("Consolas", 8.5f);
        grpLog.Controls.Add(_lstLog);
        root.Controls.Add(grpLog, 0, 3);

        Controls.Add(root);
    }

    private static void SetupGrid(DataGridView dgv)
    {
        dgv.Dock = DockStyle.Fill;
        dgv.ReadOnly = true;
        dgv.AllowUserToAddRows = false;
        dgv.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        dgv.MultiSelect = false;
        dgv.AutoGenerateColumns = false;
        dgv.RowHeadersVisible = false;
        dgv.Font = new Font("Segoe UI", 9);

        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Visit", DataPropertyName = "VisitId", Width = 60 });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "STT", DataPropertyName = "QueueNumber", Width = 42 });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Họ tên", DataPropertyName = "FullName", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Trạng thái", DataPropertyName = "StatusText", Width = 185 });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Toa?", DataPropertyName = "HasRx", Width = 54 });
    }

    private void WireEvents()
    {
        _gateway.ConnectionStateChanged += (ok, msg) => SafeUi(() =>
        {
            _lblConn.Text = ok ? $"● {msg}" : $"○ {msg}";
            _lblConn.ForeColor = ok ? Color.LightGreen : Color.OrangeRed;
        });

        _gateway.QueueModeChanged += isLive => SafeUi(() =>
        {
            _lblMode.Text = isLive ? "HÀNG CHỜ: LIVE SERVER" : "HÀNG CHỜ: MẪU CỤC BỘ";
            _lblMode.ForeColor = isLive ? Color.LightGreen : Color.Khaki;
        });

        _gateway.LogReceived += msg => SafeUi(() => AddLog(msg));
        _gateway.DataUpdated += snap => SafeUi(() =>
        {
            BindPatients(snap.Patients);
            RenderSummary(snap.Summary);
        });

        _btnCall.Click += async (_, _) => await CallNextAsync();
        _btnDispense.Click += async (_, _) =>
        {
            if (_activePatient is null)
            {
                MessageBox.Show(this, "Vui lòng gọi bệnh nhân chờ thuốc trước.", "Quầy thuốc", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            await ExecuteDispenseAsync(_activePatient.VisitId);
        };
        _btnTestRejectD7.Click += async (_, _) =>
        {
            if (_dgvAll.SelectedRows.Count == 0)
            {
                MessageBox.Show(this, "Hãy chọn 1 bệnh nhân (ví dụ V001 đang chờ P1 chưa có toa).", "Test D7", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string? vid = _dgvAll.SelectedRows[0].Cells[0].Value?.ToString();
            if (!string.IsNullOrEmpty(vid)) await ExecuteDispenseAsync(vid);
        };
        _btnRefreshSummary.Click += async (_, _) => await _gateway.GetSummaryAsync();
    }

    private void BindPatients(List<F5PatientItem> all)
    {
        var ready = all.Where(p => p.Status == PatientStatus.CHO_QUAY_THUOC)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.QueueNumber).ToList();

        _dgvReady.DataSource = ready.Select(p => new
        {
            p.VisitId,
            p.QueueNumber,
            p.FullName,
            StatusText = p.Status.ToDisplayText(p.IsCalled),
            HasRx = p.Prescription is not null ? "Có" : "KHÔNG"
        }).ToList();

        _dgvAll.DataSource = all.OrderBy(p => p.QueueNumber).Select(p => new
        {
            p.VisitId,
            p.QueueNumber,
            p.FullName,
            StatusText = p.Status.ToDisplayText(p.IsCalled),
            HasRx = p.Prescription is not null ? "Có" : "Chưa"
        }).ToList();

        var called = ready.FirstOrDefault(p => p.IsCalled);
        if (called is not null) ShowPrescription(called);
        else if (_activePatient is not null && ready.All(p => p.VisitId != _activePatient.VisitId)) ShowPrescription(null);
    }

    private void ShowPrescription(F5PatientItem? p)
    {
        _activePatient = p;
        if (p is null)
        {
            _txtRxDetail.Text = "Chưa có bệnh nhân đang gọi tại quầy thuốc.";
            return;
        }
        if (p.Prescription is null)
        {
            _txtRxDetail.Text = $"CẢNH BÁO: BN #{p.QueueNumber} ({p.FullName}) CHƯA CÓ TOA THUỐC!";
            return;
        }
        var rx = p.Prescription;
        string nextOrder = rx.NextVisitOrder switch
        {
            "ENDOSCOPY" => "Nội soi (vào thẳng P3 lần sau - D3)",
            "AUDIOMETRY" => "Đo thính lực (vào thẳng P2 lần sau - D3)",
            _ => "Không có"
        };
        _txtRxDetail.Text =
            $"BỆNH NHÂN : #{p.QueueNumber} — {p.FullName} ({p.PatientCode} / {p.VisitId})\r\n" +
            $"TRẠNG THÁI: {p.Status.ToDisplayText(p.IsCalled)}\r\n" +
            $"MÃ TOA    : {rx.PrescriptionId}  ({rx.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm})\r\n" +
            $"CHẨN ĐOÁN : {rx.Diagnosis}\r\n" +
            $"--------------------------------------------------\r\n" +
            $"ĐƠN THUỐC:\r\n  • " + string.Join("\r\n  • ", rx.Medications) + "\r\n" +
            $"--------------------------------------------------\r\n" +
            $"CHỈ ĐỊNH LẦN SAU: {nextOrder}\r\n" +
            $"NGÀY TÁI KHÁM   : {rx.FollowUpDate ?? "Không hẹn"}";
    }

    private async Task CallNextAsync()
    {
        _btnCall.Enabled = false;
        try
        {
            var res = await _gateway.CallNextAsync();
            if (!res.Ok)
            {
                MessageBox.Show(this, res.Message, "Quầy thuốc", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (res.Data is not null) ShowPrescription(res.Data);
            AddLog(res.Message);
        }
        finally
        {
            if (!IsDisposed) _btnCall.Enabled = true;
        }
    }

    private async Task ExecuteDispenseAsync(string visitId)
    {
        var res = await _gateway.DispenseMedicineAsync(visitId);
        if (!res.Ok)
        {
            AddLog($"[TỪ CHỐI PHÁT THUỐC] {res.Message}");
            MessageBox.Show(this, res.Message, "Từ chối phát thuốc (D7)", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        AddLog($"[ĐÃ PHÁT THUỐC] {res.Message}");
        MessageBox.Show(this, res.Message, "Phát thuốc thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void RenderSummary(F5SummaryReport s)
    {
        string flag = s.IsConsistent ? "KHỚP 100% (0 kẹt / 0 trùng STT)" : "CẢNH BÁO LỆCH DỮ LIỆU!";
        _lblSummary.Text =
            $"Tổng ĐK:{s.TotalRegistered} | ChờP1:{s.CountChoP1} | KhámP1:{s.CountDangKhamP1} | P2:{s.CountChoP2} | P3:{s.CountChoP3} | QuayLạiP1:{s.CountQuayLaiP1} | Thuốc:{s.CountChoQuayThuoc} | HoànTất:{s.CountHoanTat}\r\n" +
            $"Kẹt/Không hợp lệ: {s.StuckOrInvalidCount} | Trùng STT: {s.DuplicateQueueNumbers} => {flag}";
        _lblSummary.ForeColor = s.IsConsistent ? Color.DarkGreen : Color.DarkRed;
    }

    private void AddLog(string msg)
    {
        _lstLog.Items.Insert(0, msg);
        while (_lstLog.Items.Count > 150) _lstLog.Items.RemoveAt(_lstLog.Items.Count - 1);
    }

    private void SafeUi(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _ = _gateway.DisposeAsync();
        base.OnFormClosing(e);
    }
}