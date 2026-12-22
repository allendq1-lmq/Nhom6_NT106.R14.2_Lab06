using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EntClinic.Protocol;

namespace EntClinic.Client.F5;

public sealed class Room2AudiometryForm : Form
{
    private readonly F5ClinicGateway _gateway;
    private readonly Label _lblConn = new();
    private readonly Label _lblMode = new();
    private readonly Label _lblCurrent = new();
    private readonly DataGridView _dgvQueue = new();
    private readonly PictureBox _picPreview = new();
    private readonly TextBox _txtFilePath = new();
    private readonly TextBox _txtDesc = new();
    private readonly Label _lblShaStatus = new();
    private readonly ProgressBar _prgUpload = new();
    private readonly ListBox _lstLog = new();
    private readonly Button _btnCall = new();
    private readonly Button _btnBrowse = new();
    private readonly Button _btnGenSample = new();
    private readonly Button _btnCreateServerVisit = new();
    private readonly Button _btnUpload = new();
    private readonly Button _btnComplete = new();

    private F5PatientItem? _activePatient;
    private FileUploadResult? _uploadedFile;
    private string? _overrideServerVisitId;
    private CancellationTokenSource? _uploadCts;

    public Room2AudiometryForm(string host, int port)
    {
        Text = "PHÒNG 2 - ĐO THÍNH LỰC (F5 - Ngô Quốc Hưng)";
        Size = new Size(1140, 740);
        MinimumSize = new Size(820, 620);
        StartPosition = FormStartPosition.Manual;
        AutoScroll = true;

        _gateway = new F5ClinicGateway("P2", "ROOM-2-AUDIO");
        BuildUi();
        WireEvents();
        Shown += async (_, _) => await _gateway.ConnectAsync(host, port);
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 75));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 25));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.FromArgb(15, 76, 129), Padding = new Padding(10, 0, 10, 0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
        header.Controls.Add(new Label
        {
            Text = "PHÒNG 2 — ĐO THÍNH LỰC",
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
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));

        var grpQueue = new GroupBox { Text = "Hàng chờ Phòng 2 (CHO_PHONG_2)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var qLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(4) };
        qLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        qLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _btnCall.Text = "Gọi bệnh nhân tiếp theo";
        _btnCall.Dock = DockStyle.Fill;
        _btnCall.BackColor = Color.FromArgb(0, 122, 204);
        _btnCall.ForeColor = Color.White;
        _btnCall.FlatStyle = FlatStyle.Flat;
        qLayout.Controls.Add(_btnCall, 0, 0);
        SetupGrid(_dgvQueue);
        qLayout.Controls.Add(_dgvQueue, 0, 1);
        grpQueue.Controls.Add(qLayout);
        body.Controls.Add(grpQueue, 0, 0);

        var grpWork = new GroupBox { Text = "Thực hiện đo & Upload thính lực đồ (NetClient thật)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var wLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(6) };
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        _lblCurrent.Text = "Chưa gọi bệnh nhân.";
        _lblCurrent.Dock = DockStyle.Fill;
        _lblCurrent.TextAlign = ContentAlignment.MiddleLeft;
        _lblCurrent.BackColor = Color.FromArgb(236, 244, 252);
        _lblCurrent.Padding = new Padding(8, 0, 0, 0);
        wLayout.Controls.Add(_lblCurrent, 0, 0);

        var fileBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        _txtFilePath.Dock = DockStyle.Fill;
        _txtFilePath.ReadOnly = true;
        _txtFilePath.Font = new Font("Segoe UI", 9);
        _btnBrowse.Text = "Chọn ảnh...";
        _btnBrowse.Dock = DockStyle.Fill;
        _btnGenSample.Text = "Sinh mẫu PNG";
        _btnGenSample.Dock = DockStyle.Fill;
        _btnCreateServerVisit.Text = "Tạo VisitId thật";
        _btnCreateServerVisit.Dock = DockStyle.Fill;
        fileBar.Controls.Add(_txtFilePath, 0, 0);
        fileBar.Controls.Add(_btnBrowse, 1, 0);
        fileBar.Controls.Add(_btnGenSample, 2, 0);
        fileBar.Controls.Add(_btnCreateServerVisit, 3, 0);
        wLayout.Controls.Add(fileBar, 0, 1);

        _picPreview.Dock = DockStyle.Fill;
        _picPreview.SizeMode = PictureBoxSizeMode.Zoom;
        _picPreview.BorderStyle = BorderStyle.FixedSingle;
        _picPreview.BackColor = Color.White;
        wLayout.Controls.Add(_picPreview, 0, 2);

        wLayout.Controls.Add(new Label
        {
            Text = "Mô tả kết quả đo thính lực (sẽ gửi kèm COMPLETE_ROOM):",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Regular),
            ForeColor = Color.DimGray
        }, 0, 3);

        _txtDesc.Dock = DockStyle.Fill;
        _txtDesc.Multiline = true;
        _txtDesc.ScrollBars = ScrollBars.Vertical;
        _txtDesc.Font = new Font("Segoe UI", 9.2f);
        wLayout.Controls.Add(_txtDesc, 0, 4);

        var progPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        progPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        progPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        _prgUpload.Dock = DockStyle.Fill;
        _lblShaStatus.Dock = DockStyle.Fill;
        _lblShaStatus.Font = new Font("Consolas", 8.5f);
        _lblShaStatus.Text = "SHA-256: chưa upload.";
        progPanel.Controls.Add(_prgUpload, 0, 0);
        progPanel.Controls.Add(_lblShaStatus, 0, 1);
        wLayout.Controls.Add(progPanel, 0, 5);

        var btnRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _btnUpload.Text = "1. Upload thính lực đồ";
        _btnUpload.Dock = DockStyle.Fill;
        _btnUpload.TextAlign = ContentAlignment.MiddleCenter;
        _btnUpload.BackColor = Color.FromArgb(40, 130, 90);
        _btnUpload.ForeColor = Color.White;
        _btnUpload.FlatStyle = FlatStyle.Flat;
        _btnComplete.Text = "2. Hoàn tất → Về P1";
        _btnComplete.Dock = DockStyle.Fill;
        _btnComplete.TextAlign = ContentAlignment.MiddleCenter;
        _btnComplete.BackColor = Color.FromArgb(142, 68, 173);
        _btnComplete.ForeColor = Color.White;
        _btnComplete.FlatStyle = FlatStyle.Flat;
        btnRow.Controls.Add(_btnUpload, 0, 0);
        btnRow.Controls.Add(_btnComplete, 1, 0);
        wLayout.Controls.Add(btnRow, 0, 6);

        grpWork.Controls.Add(wLayout);
        body.Controls.Add(grpWork, 1, 0);
        root.Controls.Add(body, 0, 1);

        var grpLog = new GroupBox { Text = "Nhật ký TCP & Broadcast thời gian thực (P2)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9, FontStyle.Bold) };
        _lstLog.Dock = DockStyle.Fill;
        _lstLog.Font = new Font("Consolas", 8.5f);
        grpLog.Controls.Add(_lstLog);
        root.Controls.Add(grpLog, 0, 2);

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

        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "STT", DataPropertyName = "QueueNumber", Width = 46 });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Họ tên", DataPropertyName = "FullName", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Nguồn vào", DataPropertyName = "EntrySource", Width = 96 });
        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Trạng thái", DataPropertyName = "StatusText", Width = 148 });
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
        _gateway.DataUpdated += snap => SafeUi(() => BindQueue(snap.Patients));

        _btnCall.Click += async (_, _) => await CallNextAsync();
        _btnBrowse.Click += (_, _) => BrowseImage();
        _btnGenSample.Click += (_, _) => GenerateSampleForActive();
        _btnCreateServerVisit.Click += async (_, _) => await CreateServerVisitAsync();
        _btnUpload.Click += async (_, _) => await UploadAsync();
        _btnComplete.Click += async (_, _) => await CompleteAsync();
    }

    private void BindQueue(List<F5PatientItem> all)
    {
        var list = all.Where(p => p.Status == PatientStatus.CHO_PHONG_2)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.QueueNumber).ToList();

        var called = list.FirstOrDefault(p => p.IsCalled);
        if (called is not null) SetActivePatient(called, _activePatient?.VisitId == called.VisitId);
        else if (_activePatient is not null && list.All(p => p.VisitId != _activePatient.VisitId)) SetActivePatient(null, false);

        _dgvQueue.DataSource = list.Select(p => new
        {
            p.QueueNumber,
            p.FullName,
            EntrySource = p.EntrySource == "CHI_DINH_CU_D3" ? "Toa cũ (D3)" : "Từ P1",
            StatusText = p.Status.ToDisplayText(p.IsCalled)
        }).ToList();
    }

    private void SetActivePatient(F5PatientItem? p, bool keepUploadState)
    {
        _activePatient = p;
        if (p is null)
        {
            _lblCurrent.Text = "Chưa gọi bệnh nhân.";
            _lblCurrent.BackColor = Color.FromArgb(236, 244, 252);
            if (!keepUploadState) ResetUploadState();
            return;
        }
        string d3 = p.EntrySource == "CHI_DINH_CU_D3" ? " [VÀO THẲNG TỪ TOA CŨ - D3]" : "";
        _lblCurrent.Text = $"Đang đo: STT #{p.QueueNumber} - {p.FullName} ({p.VisitId}){d3}";
        _lblCurrent.BackColor = p.EntrySource == "CHI_DINH_CU_D3" ? Color.FromArgb(255, 243, 205) : Color.FromArgb(212, 237, 218);
        if (!keepUploadState) ResetUploadState();
    }

    private void ResetUploadState()
    {
        _uploadedFile = null;
        _overrideServerVisitId = null;
        _prgUpload.Value = 0;
        _lblShaStatus.Text = "SHA-256: chưa upload.";
        _lblShaStatus.ForeColor = Color.Black;
    }

    private async Task CallNextAsync()
    {
        _btnCall.Enabled = false;
        try
        {
            var res = await _gateway.CallNextAsync();
            if (!res.Ok)
            {
                MessageBox.Show(this, res.Message, "Phòng 2", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (res.Data is not null) SetActivePatient(res.Data, false);
            AddLog(res.Message);
        }
        finally
        {
            if (!IsDisposed) _btnCall.Enabled = true;
        }
    }

    private async Task CreateServerVisitAsync()
    {
        _btnCreateServerVisit.Enabled = false;
        try
        {
            string code = _activePatient?.PatientCode ?? $"P2-{DateTime.Now:HHmmss}";
            string name = _activePatient?.FullName ?? "BN Test Thính Lực";
            var res = await _gateway.RegisterTestPatientOnServerAsync(code, name, true, "P2");
            if (!res.Ok || res.Data is null)
            {
                MessageBox.Show(this, res.Message, "Tạo VisitId thật trên Server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _overrideServerVisitId = res.Data.VisitId;
            AddLog(res.Message);
            MessageBox.Show(this, $"{res.Message}\nLần upload tiếp theo sẽ gắn vào VisitId thật này.", "Thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            if (!IsDisposed) _btnCreateServerVisit.Enabled = true;
        }
    }

    private void BrowseImage()
    {
        using var ofd = new OpenFileDialog { Filter = "Ảnh y khoa|*.png;*.jpg;*.jpeg;*.bmp|Tất cả|*.*" };
        if (ofd.ShowDialog(this) == DialogResult.OK) LoadPreviewFile(ofd.FileName);
    }

    private void GenerateSampleForActive()
    {
        string code = _activePatient?.PatientCode ?? "BN_MAU";
        string name = _activePatient?.FullName ?? "Mẫu đo thính lực";
        string vid = _overrideServerVisitId ?? _activePatient?.VisitId ?? "V_MAU";
        Directory.CreateDirectory(MedicalSampleGenerator.SampleFolder);
        string path = Path.Combine(MedicalSampleGenerator.SampleFolder, $"audiogram_{vid}.png");
        MedicalSampleGenerator.GenerateAudiogramSample(path, code, name, vid);
        LoadPreviewFile(path);
        if (string.IsNullOrWhiteSpace(_txtDesc.Text))
            _txtDesc.Text = "Tai phải ngưỡng nghe bình thường; Tai trái giảm nhẹ tần số 2k-4k Hz.";
        AddLog($"Đã sinh thính lực đồ mẫu: {path}");
    }

    private void LoadPreviewFile(string path)
    {
        try
        {
            _txtFilePath.Text = path;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var img = Image.FromStream(fs);
            var old = _picPreview.Image;
            _picPreview.Image = new Bitmap(img);
            old?.Dispose();
            _lblShaStatus.Text = $"Đã chọn: {MedicalSampleGenerator.FormatBytes(new FileInfo(path).Length)} (sẵn sàng upload)";
            _lblShaStatus.ForeColor = Color.DimGray;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không đọc được ảnh: {ex.Message}", "Lỗi ảnh", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task UploadAsync()
    {
        if (string.IsNullOrWhiteSpace(_txtFilePath.Text) || !File.Exists(_txtFilePath.Text))
        {
            MessageBox.Show(this, "Vui lòng chọn hoặc sinh ảnh thính lực đồ trước.", "Phòng 2", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string? visitId = _overrideServerVisitId ?? _activePatient?.VisitId;
        if (string.IsNullOrWhiteSpace(visitId))
        {
            MessageBox.Show(this, "Hãy gọi bệnh nhân (hoặc bấm 'Tạo VisitId thật') trước khi upload.", "Phòng 2", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _btnUpload.Enabled = false;
        _uploadCts?.Dispose();
        _uploadCts = new CancellationTokenSource();
        try
        {
            string localSha = await Sha256Helper.ComputeFileHexAsync(_txtFilePath.Text, _uploadCts.Token);
            var progress = new Progress<double>(pct =>
            {
                _prgUpload.Value = Math.Clamp((int)Math.Round(pct), 0, 100);
                _lblShaStatus.Text = $"Đang truyền chunk 64KB lên Server thật: {pct:F1}%";
            });

            FileUploadResult uploaded = await _gateway.UploadFileAsync(
                _txtFilePath.Text, visitId, "audiometry", progress, _uploadCts.Token);

            _uploadedFile = uploaded;
            if (_activePatient is not null)
                _gateway.AttachRecordIfLocalDemo(_activePatient.VisitId, uploaded, _txtDesc.Text.Trim());

            bool match = string.Equals(localSha, uploaded.Sha256, StringComparison.OrdinalIgnoreCase);
            _prgUpload.Value = 100;
            _lblShaStatus.Text = match
                ? $"SHA-256 KHỚP 100%: {uploaded.Sha256[..20]}... ({MedicalSampleGenerator.FormatBytes(uploaded.FileSize)})"
                : $"CẢNH BÁO LỆCH SHA-256: Local={localSha[..12]} vs Server={uploaded.Sha256[..12]}";
            _lblShaStatus.ForeColor = match ? Color.DarkGreen : Color.Red;
            AddLog($"Upload thính lực đồ OK: FileId={uploaded.FileId}, RelPath={uploaded.RelativePath}, Match={match}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Lỗi upload P2", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!IsDisposed) _btnUpload.Enabled = true;
        }
    }

    private async Task CompleteAsync()
    {
        if (_activePatient is null)
        {
            MessageBox.Show(this, "Chưa gọi bệnh nhân để hoàn tất.", "Phòng 2", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_uploadedFile is null)
        {
            if (MessageBox.Show(this, "Chưa upload ảnh thính lực đồ lên Server. Vẫn chuyển bệnh nhân về P1?",
                "Xác nhận", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        }

        _btnComplete.Enabled = false;
        try
        {
            var res = await _gateway.CompleteRoomAsync(_activePatient.VisitId, _uploadedFile, _txtDesc.Text.Trim());
            if (!res.Ok)
            {
                MessageBox.Show(this, res.Message, "Lỗi hoàn tất P2", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            AddLog(res.Message);
            MessageBox.Show(this, res.Message, "Đã chuyển về Phòng 1 (D2)", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _txtDesc.Clear();
            SetActivePatient(null, false);
        }
        finally
        {
            if (!IsDisposed) _btnComplete.Enabled = true;
        }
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
        _uploadCts?.Cancel();
        _uploadCts?.Dispose();
        _picPreview.Image?.Dispose();
        _ = _gateway.DisposeAsync();
        base.OnFormClosing(e);
    }
}