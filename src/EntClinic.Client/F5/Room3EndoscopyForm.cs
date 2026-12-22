using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EntClinic.Protocol;

namespace EntClinic.Client.F5;

public sealed class Room3EndoscopyForm : Form
{
    private const long MinDemoBytesD6 = 2L * 1024 * 1024;

    private readonly F5ClinicGateway _gateway;
    private readonly Label _lblConn = new();
    private readonly Label _lblMode = new();
    private readonly Label _lblCurrent = new();
    private readonly DataGridView _dgvQueue = new();
    private readonly PictureBox _picPreview = new();
    private readonly TextBox _txtFilePath = new();
    private readonly Label _lblFileInfo = new();
    private readonly TextBox _txtDesc = new();
    private readonly TextBox _txtShaReport = new();
    private readonly ProgressBar _prgUpload = new();
    private readonly ListBox _lstLog = new();
    private readonly Button _btnCall = new();
    private readonly Button _btnBrowse = new();
    private readonly Button _btnGenSample = new();
    private readonly Button _btnCreateServerVisit = new();
    private readonly Button _btnUpload = new();
    private readonly Button _btnCancelUpload = new();
    private readonly Button _btnPingStress = new();
    private readonly Button _btnComplete = new();
    private readonly Button _btnCopyPsHash = new();

    private F5PatientItem? _activePatient;
    private FileUploadResult? _uploadedFile;
    private string? _overrideServerVisitId;
    private CancellationTokenSource? _uploadCts;
    private CancellationTokenSource? _pingCts;

    public Room3EndoscopyForm(string host, int port)
    {
        Text = "PHÒNG 3 - NỘI SOI >= 2MB CHUNKED (F5 - Ngô Quốc Hưng)";
        Size = new Size(1200, 760);
        MinimumSize = new Size(840, 650);
        StartPosition = FormStartPosition.Manual;
        AutoScroll = true;

        _gateway = new F5ClinicGateway("P3", "ROOM-3-ENDO");
        BuildUi();
        WireEvents();
        Shown += async (_, _) => await _gateway.ConnectAsync(host, port);
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 76));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 24));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.FromArgb(0, 96, 100), Padding = new Padding(10, 0, 10, 0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
        header.Controls.Add(new Label
        {
            Text = "PHÒNG 3 — NỘI SOI ENT",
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
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 41));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 59));

        var grpQueue = new GroupBox { Text = "Hàng chờ Phòng 3 (CHO_PHONG_3)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var qLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(4) };
        qLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        qLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _btnCall.Text = "Gọi bệnh nhân nội soi tiếp theo";
        _btnCall.Dock = DockStyle.Fill;
        _btnCall.BackColor = Color.FromArgb(0, 131, 143);
        _btnCall.ForeColor = Color.White;
        _btnCall.FlatStyle = FlatStyle.Flat;
        qLayout.Controls.Add(_btnCall, 0, 0);
        SetupGrid(_dgvQueue);
        qLayout.Controls.Add(_dgvQueue, 0, 1);
        grpQueue.Controls.Add(qLayout);
        body.Controls.Add(grpQueue, 0, 0);

        var grpWork = new GroupBox { Text = "Upload ảnh nội soi >= 2MB qua EntClinic.Protocol (MsgType.FileChunk 0x04)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var wLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Padding = new Padding(6) };
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        wLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        _lblCurrent.Text = "Chưa gọi bệnh nhân.";
        _lblCurrent.Dock = DockStyle.Fill;
        _lblCurrent.TextAlign = ContentAlignment.MiddleLeft;
        _lblCurrent.BackColor = Color.FromArgb(224, 242, 241);
        _lblCurrent.Padding = new Padding(8, 0, 0, 0);
        wLayout.Controls.Add(_lblCurrent, 0, 0);

        var fileBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 146));
        fileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        _txtFilePath.Dock = DockStyle.Fill;
        _txtFilePath.ReadOnly = true;
        _txtFilePath.Font = new Font("Segoe UI", 9);
        _btnBrowse.Text = "Chọn file...";
        _btnBrowse.Dock = DockStyle.Fill;
        _btnGenSample.Text = "Sinh BMP 3.51 MB";
        _btnGenSample.Dock = DockStyle.Fill;
        _btnCreateServerVisit.Text = "Tạo VisitId thật";
        _btnCreateServerVisit.Dock = DockStyle.Fill;
        fileBar.Controls.Add(_txtFilePath, 0, 0);
        fileBar.Controls.Add(_btnBrowse, 1, 0);
        fileBar.Controls.Add(_btnGenSample, 2, 0);
        fileBar.Controls.Add(_btnCreateServerVisit, 3, 0);
        wLayout.Controls.Add(fileBar, 0, 1);

        _lblFileInfo.Dock = DockStyle.Fill;
        _lblFileInfo.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
        _lblFileInfo.Text = "Chưa chọn ảnh nội soi (yêu cầu D6: >= 2 MB).";
        _lblFileInfo.ForeColor = Color.DimGray;
        wLayout.Controls.Add(_lblFileInfo, 0, 2);

        _picPreview.Dock = DockStyle.Fill;
        _picPreview.SizeMode = PictureBoxSizeMode.Zoom;
        _picPreview.BorderStyle = BorderStyle.FixedSingle;
        _picPreview.BackColor = Color.FromArgb(20, 20, 24);
        wLayout.Controls.Add(_picPreview, 0, 3);

        wLayout.Controls.Add(new Label
        {
            Text = "Mô tả kết quả nội soi Tai Mũi Họng (gửi kèm COMPLETE_ROOM):",
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8.8f),
            ForeColor = Color.DimGray
        }, 0, 4);

        _txtDesc.Dock = DockStyle.Fill;
        _txtDesc.Multiline = true;
        _txtDesc.ScrollBars = ScrollBars.Vertical;
        _txtDesc.Font = new Font("Segoe UI", 9.2f);
        wLayout.Controls.Add(_txtDesc, 0, 5);

        var hashPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        hashPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hashPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 146));
        hashPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        hashPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _prgUpload.Dock = DockStyle.Fill;
        hashPanel.Controls.Add(_prgUpload, 0, 0);
        hashPanel.SetColumnSpan(_prgUpload, 2);
        _txtShaReport.Dock = DockStyle.Fill;
        _txtShaReport.Multiline = true;
        _txtShaReport.ReadOnly = true;
        _txtShaReport.Font = new Font("Consolas", 8.5f);
        _txtShaReport.Text = "SHA-256 gốc & kết quả Server (RelativePath / FileId / SHA-256) sẽ hiển thị tại đây.";
        hashPanel.Controls.Add(_txtShaReport, 0, 1);
        _btnCopyPsHash.Text = "Copy lệnh\nGet-FileHash";
        _btnCopyPsHash.Dock = DockStyle.Fill;
        _btnCopyPsHash.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        hashPanel.Controls.Add(_btnCopyPsHash, 1, 1);
        wLayout.Controls.Add(hashPanel, 0, 6);

        var btnRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        _btnUpload.Text = "1. Upload 64KB";
        _btnUpload.Dock = DockStyle.Fill;
        _btnUpload.TextAlign = ContentAlignment.MiddleCenter;
        _btnUpload.BackColor = Color.FromArgb(46, 125, 50);
        _btnUpload.ForeColor = Color.White;
        _btnUpload.FlatStyle = FlatStyle.Flat;
        _btnCancelUpload.Text = "Hủy";
        _btnCancelUpload.Dock = DockStyle.Fill;
        _btnCancelUpload.Enabled = false;
        _btnPingStress.Text = "Ping 5s";
        _btnPingStress.Dock = DockStyle.Fill;
        _btnPingStress.TextAlign = ContentAlignment.MiddleCenter;
        _btnPingStress.BackColor = Color.FromArgb(2, 119, 189);
        _btnPingStress.ForeColor = Color.White;
        _btnPingStress.FlatStyle = FlatStyle.Flat;
        _btnComplete.Text = "2. Hoàn tất → Về P1";
        _btnComplete.Dock = DockStyle.Fill;
        _btnComplete.BackColor = Color.FromArgb(142, 68, 173);
        _btnComplete.ForeColor = Color.White;
        _btnComplete.FlatStyle = FlatStyle.Flat;
        btnRow.Controls.Add(_btnUpload, 0, 0);
        btnRow.Controls.Add(_btnCancelUpload, 1, 0);
        btnRow.Controls.Add(_btnPingStress, 2, 0);
        btnRow.Controls.Add(_btnComplete, 3, 0);
        wLayout.Controls.Add(btnRow, 0, 7);

        grpWork.Controls.Add(wLayout);
        body.Controls.Add(grpWork, 1, 0);
        root.Controls.Add(body, 0, 1);

        var grpLog = new GroupBox { Text = "Nhật ký gói tin TCP, Broadcast FILE_UPLOADED & độ trễ PING (P3)", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9, FontStyle.Bold) };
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

        dgv.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "STT", DataPropertyName = "QueueNumber", Width = 44 });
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
        _btnBrowse.Click += (_, _) => BrowseFile();
        _btnGenSample.Click += (_, _) => GenerateLargeEndoscopySample();
        _btnCreateServerVisit.Click += async (_, _) => await CreateServerVisitAsync();
        _btnUpload.Click += async (_, _) => await UploadAsync();
        _btnCancelUpload.Click += (_, _) => _uploadCts?.Cancel();
        _btnPingStress.Click += async (_, _) => await RunPingStressAsync();
        _btnComplete.Click += async (_, _) => await CompleteAsync();
        _btnCopyPsHash.Click += (_, _) => CopyPowerShellCheckCommand();
    }

    private void BindQueue(List<F5PatientItem> all)
    {
        var list = all.Where(p => p.Status == PatientStatus.CHO_PHONG_3)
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
            _lblCurrent.BackColor = Color.FromArgb(224, 242, 241);
            if (!keepUploadState) ResetUploadState();
            return;
        }
        string d3 = p.EntrySource == "CHI_DINH_CU_D3" ? " [VÀO THẲNG TỪ TOA CŨ - D3]" : "";
        _lblCurrent.Text = $"Đang nội soi: STT #{p.QueueNumber} - {p.FullName} ({p.VisitId}){d3}";
        _lblCurrent.BackColor = p.EntrySource == "CHI_DINH_CU_D3" ? Color.FromArgb(255, 243, 205) : Color.FromArgb(200, 230, 201);
        if (!keepUploadState) ResetUploadState();
    }

    private void ResetUploadState()
    {
        _uploadedFile = null;
        _overrideServerVisitId = null;
        _prgUpload.Value = 0;
        _txtShaReport.BackColor = SystemColors.Window;
        _txtShaReport.Text = "SHA-256 gốc & kết quả Server (RelativePath / FileId / SHA-256) sẽ hiển thị tại đây.";
    }

    private async Task CallNextAsync()
    {
        _btnCall.Enabled = false;
        try
        {
            var res = await _gateway.CallNextAsync();
            if (!res.Ok)
            {
                MessageBox.Show(this, res.Message, "Phòng 3", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            string code = _activePatient?.PatientCode ?? $"P3-{DateTime.Now:HHmmss}";
            string name = _activePatient?.FullName ?? "BN Test Nội Soi D6";
            var res = await _gateway.RegisterTestPatientOnServerAsync(code, name, true, "P3");
            if (!res.Ok || res.Data is null)
            {
                MessageBox.Show(this, res.Message, "Tạo VisitId thật trên Server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _overrideServerVisitId = res.Data.VisitId;
            AddLog(res.Message);
            MessageBox.Show(this, $"{res.Message}\nLần upload D6 tiếp theo sẽ gắn vào VisitId thật này.", "Thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            if (!IsDisposed) _btnCreateServerVisit.Enabled = true;
        }
    }

    private void BrowseFile()
    {
        using var ofd = new OpenFileDialog { Filter = "Ảnh nội soi|*.bmp;*.png;*.jpg;*.jpeg|Tất cả|*.*" };
        if (ofd.ShowDialog(this) == DialogResult.OK) LoadFile(ofd.FileName);
    }

    private void GenerateLargeEndoscopySample()
    {
        string code = _activePatient?.PatientCode ?? "BN_MAU";
        string name = _activePatient?.FullName ?? "Mẫu nội soi D6";
        string vid = _overrideServerVisitId ?? _activePatient?.VisitId ?? "V_MAU";
        Directory.CreateDirectory(MedicalSampleGenerator.SampleFolder);
        string path = Path.Combine(MedicalSampleGenerator.SampleFolder, $"endoscopy_{vid}_3_5MB.bmp");
        MedicalSampleGenerator.GenerateEndoscopySampleBmp(path, code, name, vid);
        LoadFile(path);
        if (string.IsNullOrWhiteSpace(_txtDesc.Text))
            _txtDesc.Text = "Nội soi tai mũi họng: màng nhĩ nguyên vẹn, nón sáng rõ, niêm mạc mũi hồng đều, không tụ dịch.";
        AddLog($"Đã tạo ảnh nội soi mẫu >= 2MB: {path}");
    }

    private void LoadFile(string path)
    {
        try
        {
            _txtFilePath.Text = path;
            long size = new FileInfo(path).Length;
            int chunks = Math.Max(1, (int)((size + FileChunkPacket.DefaultChunkSize - 1) / FileChunkPacket.DefaultChunkSize));
            bool okD6 = size >= MinDemoBytesD6;

            _lblFileInfo.Text = okD6
                ? $"ĐẠT CHUẨN D6: {MedicalSampleGenerator.FormatBytes(size)} ({chunks} chunks x 64 KB)."
                : $"CẢNH BÁO: File chỉ {MedicalSampleGenerator.FormatBytes(size)} (< 2 MB, chưa đủ yêu cầu D6!).";
            _lblFileInfo.ForeColor = okD6 ? Color.DarkGreen : Color.DarkOrange;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var img = Image.FromStream(fs);
            var old = _picPreview.Image;
            _picPreview.Image = new Bitmap(img);
            old?.Dispose();
        }
        catch (Exception ex)
        {
            _lblFileInfo.Text = $"Không preview được (vẫn upload nhị phân bình thường): {ex.Message}";
            _lblFileInfo.ForeColor = Color.DarkOrange;
        }
    }

    private async Task UploadAsync()
    {
        if (string.IsNullOrWhiteSpace(_txtFilePath.Text) || !File.Exists(_txtFilePath.Text))
        {
            MessageBox.Show(this, "Hãy chọn file ảnh hoặc bấm 'Sinh BMP 3.51 MB'.", "Phòng 3", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string? visitId = _overrideServerVisitId ?? _activePatient?.VisitId;
        if (string.IsNullOrWhiteSpace(visitId))
        {
            MessageBox.Show(this, "Hãy gọi bệnh nhân (hoặc bấm 'Tạo VisitId thật') trước khi upload.", "Phòng 3", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _btnUpload.Enabled = false;
        _btnCancelUpload.Enabled = true;
        _uploadCts?.Dispose();
        _uploadCts = new CancellationTokenSource();
        try
        {
            string localSha = await Sha256Helper.ComputeFileHexAsync(_txtFilePath.Text, _uploadCts.Token);
            var progress = new Progress<double>(pct =>
            {
                _prgUpload.Value = Math.Clamp((int)Math.Round(pct), 0, 100);
                _txtShaReport.Text = $"Đang truyền bất đồng bộ chunk 64KB lên Server thật: {pct:F1}%";
            });

            FileUploadResult uploaded = await _gateway.UploadFileAsync(
                _txtFilePath.Text, visitId, "endoscopy", progress, _uploadCts.Token);

            _uploadedFile = uploaded;
            if (_activePatient is not null)
                _gateway.AttachRecordIfLocalDemo(_activePatient.VisitId, uploaded, _txtDesc.Text.Trim());

            bool match = string.Equals(localSha, uploaded.Sha256, StringComparison.OrdinalIgnoreCase);
            _prgUpload.Value = 100;
            _txtShaReport.BackColor = match ? Color.FromArgb(228, 250, 232) : Color.MistyRose;
            _txtShaReport.Text =
                $"KẾT QUẢ D6: {(match ? "SHA-256 KHỚP 100%" : "LỆCH SHA-256")} ({MedicalSampleGenerator.FormatBytes(uploaded.FileSize)})\r\n" +
                $"Local : {localSha}\r\n" +
                $"Server: {uploaded.Sha256}\r\n" +
                $"FileId: {uploaded.FileId} | RelativePath: {uploaded.RelativePath}";
            AddLog($"[D6 {(match ? "PASS" : "FAIL")}] Visit={visitId} FileId={uploaded.FileId} Rel={uploaded.RelativePath}");
        }
        catch (OperationCanceledException)
        {
            _txtShaReport.Text = "Đã hủy truyền file.";
            AddLog("Đã hủy upload file D6.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Lỗi upload D6", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!IsDisposed)
            {
                _btnUpload.Enabled = true;
                _btnCancelUpload.Enabled = false;
            }
        }
    }

    private async Task RunPingStressAsync()
    {
        _btnPingStress.Enabled = false;
        _pingCts?.Dispose();
        _pingCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            int count = 0;
            while (!_pingCts.IsCancellationRequested)
            {
                var (ok, ms, msg) = await _gateway.SendPingAsync(_pingCts.Token);
                count++;
                AddLog($"[PING #{count}] {(ok ? "OK" : "ERR")} {msg}");
                if (!ok) break;
                await Task.Delay(300, _pingCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!IsDisposed) _btnPingStress.Enabled = true;
        }
    }

    private async Task CompleteAsync()
    {
        if (_activePatient is null)
        {
            MessageBox.Show(this, "Chưa gọi bệnh nhân đang nội soi.", "Phòng 3", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_uploadedFile is null)
        {
            if (MessageBox.Show(this, "Chưa upload ảnh nội soi cho lượt này. Vẫn chuyển bệnh nhân về P1?",
                "Xác nhận", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        }

        _btnComplete.Enabled = false;
        try
        {
            var res = await _gateway.CompleteRoomAsync(_activePatient.VisitId, _uploadedFile, _txtDesc.Text.Trim());
            if (!res.Ok)
            {
                MessageBox.Show(this, res.Message, "Lỗi hoàn tất P3", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            AddLog(res.Message);
            MessageBox.Show(this, res.Message, "Đã chuyển về Phòng 1 (D2/D3)", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _txtDesc.Clear();
            SetActivePatient(null, false);
        }
        finally
        {
            if (!IsDisposed) _btnComplete.Enabled = true;
        }
    }

    private void CopyPowerShellCheckCommand()
    {
        string local = _txtFilePath.Text;
        string serverRel = _uploadedFile?.RelativePath ?? "<RelativePath_tu_Server>";
        string cmd =
            $"$local = (Get-FileHash -Algorithm SHA256 \"{local}\").Hash; " +
            $"$server = (Get-FileHash -Algorithm SHA256 \"<ThuMucStorageServer>\\{serverRel}\").Hash; " +
            $"Write-Host \"Local : $local\"; Write-Host \"Server: $server\"; Write-Host \"MATCH : $($local -eq $server)\"";
        try
        {
            Clipboard.SetText(cmd);
            AddLog("Đã copy lệnh Get-FileHash vào Clipboard (thay <ThuMucStorageServer> bằng đường dẫn StorageDirectory trên máy Server).");
        }
        catch (ExternalException ex)
        {
            MessageBox.Show(this, $"Clipboard đang bận: {ex.Message}\n\n{cmd}", "Lệnh PowerShell D6", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
        _pingCts?.Cancel();
        _pingCts?.Dispose();
        _picPreview.Image?.Dispose();
        _ = _gateway.DisposeAsync();
        base.OnFormClosing(e);
    }
}   