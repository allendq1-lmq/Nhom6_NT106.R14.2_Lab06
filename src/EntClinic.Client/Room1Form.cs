using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Client;

/// <summary>
/// Cửa sổ Phòng 1 — Bác sĩ khám (F4): gọi số không nghẽn UI, hiển thị thứ tự đứng (D2),
/// khôi phục BN đang khám sau khi sập Server (D4), xử lý từ chối chỉ định trùng (D3),
/// tải ảnh nội soi/thính lực đồ >= 2MB bất đồng bộ kèm SHA-256 (D6), và kê toa tái khám (D7).
/// </summary>
public sealed class Room1Form : Form
{
    private readonly string _host;
    private readonly int _port;
    private readonly NetClient _client;
    private readonly Dictionary<string, DownloadedFile> _imageCache = new();

    private QueueItemDto? _currentPatient;
    private DownloadedFile? _currentDownloadedFile;
    private CancellationTokenSource? _imageLoadCts;
    private bool _serverSupportsFullState = true;

    private readonly Label lblConnStatus = new() { AutoSize = true, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Text = "Trạng thái: Đang kết nối..." };
    private readonly Button btnSync = new() { AutoSize = true, Text = "Đồng bộ lại" };

    private readonly Button btnCallNext = new() { Height = 38, Dock = DockStyle.Top, BackColor = Color.FromArgb(20, 125, 70), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10F, FontStyle.Bold), Text = "Gọi số tiếp theo (Phòng 1)" };
    private readonly DataGridView dgvQueue = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false
    };

    private readonly Label lblCurrentPatient = new() { AutoSize = true, Font = new Font("Segoe UI", 10.5F, FontStyle.Bold), Text = "Chưa có bệnh nhân đang khám" };
    private readonly Label lblErrorBanner = new() { AutoSize = true, BackColor = Color.MistyRose, ForeColor = Color.DarkRed, Visible = false, Padding = new Padding(6), MaximumSize = new Size(650, 0) };
    private readonly Button btnOrderP2 = new() { AutoSize = true, Text = "Chỉ định đo thính lực (P2)" };
    private readonly Button btnOrderP3 = new() { AutoSize = true, Text = "Chỉ định nội soi (P3)" };

    private readonly ListBox lstCurrentResults = new() { Dock = DockStyle.Fill };
    private readonly ListBox lstPastEndoscopy = new() { Dock = DockStyle.Fill };
    private readonly ListBox lstPastAudiometry = new() { Dock = DockStyle.Fill };
    private readonly ListBox lstPastPrescriptions = new() { Dock = DockStyle.Fill };

    private readonly ProgressBar prgImageLoad = new() { Dock = DockStyle.Top, Height = 12 };
    private readonly PictureBox picPreview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly Label lblImageMeta = new() { AutoSize = true, MaximumSize = new Size(340, 0), Text = "Chọn mục kết quả để xem ảnh." };
    private readonly Button btnOpenFullImage = new() { AutoSize = true, Enabled = false, Text = "Mở ảnh gốc & SHA-256" };

    private readonly TextBox txtMedications = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, PlaceholderText = "Nhập toa thuốc..." };
    private readonly ComboBox cmbNextOrder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly DateTimePicker dtpFollowUp = new() { Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 130 };
    private readonly Button btnPrescribe = new() { AutoSize = true, BackColor = Color.FromArgb(24, 119, 242), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Text = "Kê toa -> Quầy thuốc" };
    private readonly TextBox txtLog = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    public Room1Form(string host, int port, string clientId)
    {
        _host = host;
        _port = port;
        _client = new NetClient(clientId);

        Text = $"Phòng 1 (Bác sĩ khám) — {clientId} ({host}:{port})";
        Size = new Size(1280, 780);
        MinimumSize = new Size(1020, 640);
        StartPosition = FormStartPosition.CenterScreen;

        BuildLayout(clientId);
        BindEvents();
    }

    private void BuildLayout(string clientId)
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8), RowCount = 2, ColumnCount = 1 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var topBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 0, 0, 6) };
        topBar.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 5, 10, 0), Text = $"Phòng: {clientId}" });
        lblConnStatus.Margin = new Padding(0, 5, 14, 0);
        topBar.Controls.Add(lblConnStatus);
        topBar.Controls.Add(btnSync);

        var mainSplit = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 420 };

        // Left: Room 1 queue + Call Next
        var leftPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        leftPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 72F));
        leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 28F));

        dgvQueue.Columns.Add("colPos", "Vị trí (#)");
        dgvQueue.Columns.Add("colStt", "STT");
        dgvQueue.Columns.Add("colName", "Họ tên");
        dgvQueue.Columns.Add("colType", "Loại");
        dgvQueue.Columns.Add("colStatus", "Trạng thái");
        dgvQueue.Columns[0].FillWeight = 55;
        dgvQueue.Columns[1].FillWeight = 45;
        dgvQueue.Columns[2].FillWeight = 135;
        dgvQueue.Columns[3].FillWeight = 85;
        dgvQueue.Columns[4].FillWeight = 115;

        leftPanel.Controls.Add(btnCallNext, 0, 0);
        leftPanel.Controls.Add(dgvQueue, 0, 1);
        leftPanel.Controls.Add(txtLog, 0, 2);
        mainSplit.Panel1.Controls.Add(leftPanel);

        // Right: exam workspace
        var rightPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1, Padding = new Padding(4) };
        rightPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 68F));
        rightPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 32F));

        var patientHeader = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        patientHeader.Controls.Add(lblCurrentPatient);
        patientHeader.Controls.Add(lblErrorBanner);

        var orderBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 4, 0, 4) };
        orderBar.Controls.Add(btnOrderP2);
        orderBar.Controls.Add(btnOrderP3);

        // Middle: multi-visit tabs + async image preview
        var historySplit = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 420 };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var t1 = new TabPage("Kết quả lần này"); t1.Controls.Add(lstCurrentResults);
        var t2 = new TabPage("Nội soi trước"); t2.Controls.Add(lstPastEndoscopy);
        var t3 = new TabPage("Thính lực trước"); t3.Controls.Add(lstPastAudiometry);
        var t4 = new TabPage("Toa thuốc trước"); t4.Controls.Add(lstPastPrescriptions);
        tabs.TabPages.AddRange([t1, t2, t3, t4]);
        historySplit.Panel1.Controls.Add(tabs);

        var previewLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1 };
        previewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        previewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewLayout.Controls.Add(prgImageLoad, 0, 0);
        previewLayout.Controls.Add(picPreview, 0, 1);
        previewLayout.Controls.Add(lblImageMeta, 0, 2);
        previewLayout.Controls.Add(btnOpenFullImage, 0, 3);
        historySplit.Panel2.Controls.Add(previewLayout);

        // Bottom: prescription
        var grpPrescribe = new GroupBox { Text = "Kê toa thuốc & Chỉ định lần tái khám (D3, D7)", Dock = DockStyle.Fill, Padding = new Padding(6) };
        var rxLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        rxLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        rxLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        cmbNextOrder.Items.Add(new NextOrderOption(null, "Không chỉ định lần sau"));
        cmbNextOrder.Items.Add(new NextOrderOption("PHONG_2", "Lần sau đo thính lực (P2)"));
        cmbNextOrder.Items.Add(new NextOrderOption("PHONG_3", "Lần sau nội soi (P3)"));
        cmbNextOrder.SelectedIndex = 0;

        var rxControls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        rxControls.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 6, 4, 0), Text = "Chỉ định lần sau:" });
        rxControls.Controls.Add(cmbNextOrder);
        rxControls.Controls.Add(new Label { AutoSize = true, Margin = new Padding(8, 6, 4, 0), Text = "Ngày tái khám:" });
        rxControls.Controls.Add(dtpFollowUp);
        rxControls.Controls.Add(btnPrescribe);

        rxLayout.Controls.Add(txtMedications, 0, 0);
        rxLayout.Controls.Add(rxControls, 0, 1);
        grpPrescribe.Controls.Add(rxLayout);

        rightPanel.Controls.Add(patientHeader, 0, 0);
        rightPanel.Controls.Add(orderBar, 0, 1);
        rightPanel.Controls.Add(historySplit, 0, 2);
        rightPanel.Controls.Add(grpPrescribe, 0, 3);
        mainSplit.Panel2.Controls.Add(rightPanel);

        root.Controls.Add(topBar, 0, 0);
        root.Controls.Add(mainSplit, 0, 1);
        Controls.Add(root);
    }

    private void BindEvents()
    {
        _client.ConnectionStateChanged += OnConnectionStateChanged;
        _client.EventReceived += OnServerEventReceived;

        Shown += async (_, _) => await _client.ConnectWithAutoReconnectAsync(_host, _port);
        FormClosing += async (_, _) =>
        {
            _imageLoadCts?.Cancel();
            _imageLoadCts?.Dispose();
            _client.ConnectionStateChanged -= OnConnectionStateChanged;
            _client.EventReceived -= OnServerEventReceived;
            await _client.DisposeAsync();
        };

        btnSync.Click += async (_, _) => await SyncStateAsync();
        btnCallNext.Click += async (_, _) => await CallNextAsync();
        btnOrderP2.Click += async (_, _) => await OrderDiagnosticAsync("PHONG_2");
        btnOrderP3.Click += async (_, _) => await OrderDiagnosticAsync("PHONG_3");
        btnPrescribe.Click += async (_, _) => await CreatePrescriptionAsync();
        btnOpenFullImage.Click += (_, _) => OpenFullImageModal();

        lstCurrentResults.SelectedIndexChanged += (_, _) => HandleDiagnosticSelected(lstCurrentResults);
        lstPastEndoscopy.SelectedIndexChanged += (_, _) => HandleDiagnosticSelected(lstPastEndoscopy);
        lstPastAudiometry.SelectedIndexChanged += (_, _) => HandleDiagnosticSelected(lstPastAudiometry);
    }

    private async Task CallNextAsync()
    {
        ClearErrorBanner();
        btnCallNext.Enabled = false;
        try
        {
            CommandResponse res = await _client.SendCommandAsync(
                ProtocolActions.CallNext,
                new CallNextPayload("PHONG_1"));

            if (!res.Ok)
            {
                ShowRejection("Gọi số tiếp theo", res.ErrorCode, res.ErrorMessage, showPopup: false);
                return;
            }

            if (res.Data is { } json && json.TryGetProperty("visitId", out _))
            {
                QueueItemDto? called = json.Deserialize<QueueItemDto>(FrameCodec.JsonOptions);
                if (called is not null)
                {
                    SetCurrentPatient(called);
                    AppendLog($"[Gọi số] STT #{called.QueueNumber} — {called.FullName}");
                    await LoadHistoryAsync(called.PatientCode, called.VisitId);
                }
            }
            else
            {
                AppendLog($"[CALL_NEXT] {res.Data}");
            }

            if (_serverSupportsFullState)
            {
                await SyncStateAsync();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Gọi số lỗi] {ex.Message}");
        }
        finally
        {
            if (!IsDisposed)
            {
                btnCallNext.Enabled = true;
            }
        }
    }

    private async Task OrderDiagnosticAsync(string targetRoom)
    {
        if (_currentPatient is null)
        {
            MessageBox.Show(this, "Chưa có bệnh nhân đang khám ở Phòng 1.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ClearErrorBanner();
        try
        {
            CommandResponse res = await _client.SendCommandAsync(
                ClinicActions.OrderDiagnostic,
                new OrderDiagnosticPayload(_currentPatient.VisitId, targetRoom));

            if (!res.Ok)
            {
                // D3: Hiển thị rõ ràng lý do từ chối khi chỉ định trùng trong cùng 1 lần khám.
                ShowRejection($"Chỉ định {targetRoom}", res.ErrorCode, res.ErrorMessage, showPopup: true);
                return;
            }

            AppendLog($"[Chỉ định] {_currentPatient.FullName} -> {targetRoom}");
            SetCurrentPatient(null);
            await SyncStateAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[Chỉ định lỗi] {ex.Message}");
        }
    }

    private async Task CreatePrescriptionAsync()
    {
        if (_currentPatient is null)
        {
            MessageBox.Show(this, "Chưa có bệnh nhân đang khám để kê toa.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string meds = txtMedications.Text.Trim();
        if (string.IsNullOrWhiteSpace(meds))
        {
            MessageBox.Show(this, "Vui lòng nhập nội dung toa thuốc.", "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ClearErrorBanner();
        string? nextRoom = (cmbNextOrder.SelectedItem as NextOrderOption)?.RoomCode;
        DateTime? followUp = dtpFollowUp.Checked ? dtpFollowUp.Value.Date : null;

        try
        {
            CommandResponse res = await _client.SendCommandAsync(
                ClinicActions.CreatePrescription,
                new CreatePrescriptionPayload(_currentPatient.VisitId, meds, nextRoom, followUp));

            if (!res.Ok)
            {
                ShowRejection("Kê toa", res.ErrorCode, res.ErrorMessage, showPopup: true);
                return;
            }

            AppendLog($"[Kê toa OK] {_currentPatient.FullName} -> Quầy thuốc");
            txtMedications.Clear();
            cmbNextOrder.SelectedIndex = 0;
            dtpFollowUp.Checked = false;
            SetCurrentPatient(null);
            await SyncStateAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[Kê toa lỗi] {ex.Message}");
        }
    }

    private async Task SyncStateAsync()
    {
        if (!_client.IsConnected)
        {
            return;
        }

        try
        {
            CommandResponse res = await _client.SendCommandAsync(ClinicActions.GetClinicState);
            if (IsDisposed)
            {
                return;
            }

            if (!res.Ok)
            {
                if (res.ErrorCode == ProtocolErrorCodes.UnknownAction && _serverSupportsFullState)
                {
                    _serverSupportsFullState = false;
                    AppendLog("[Info] Server chưa tích hợp GET_CLINIC_STATE.");
                }
                return;
            }

            _serverSupportsFullState = true;
            ClinicStateResult? state = res.Data?.Deserialize<ClinicStateResult>(FrameCodec.JsonOptions);
            if (state is null)
            {
                return;
            }

            RenderQueue(state.Room1Queue);

            // D4: Tự động khôi phục bệnh nhân đang khám tại Phòng 1 sau khi Server bật lại.
            if (state.CurrentRoom1Patient is not null)
            {
                bool changed = _currentPatient?.VisitId != state.CurrentRoom1Patient.VisitId;
                SetCurrentPatient(state.CurrentRoom1Patient);
                if (changed)
                {
                    await LoadHistoryAsync(state.CurrentRoom1Patient.PatientCode, state.CurrentRoom1Patient.VisitId);
                }
            }
            else if (_currentPatient is not null)
            {
                SetCurrentPatient(null);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Sync lỗi] {ex.Message}");
        }
    }

    private void RenderQueue(List<QueueItemDto> queue)
    {
        dgvQueue.Rows.Clear();
        // Server (F2) là Single Source of Truth: hiển thị nguyên thứ tự Server trả về.
        foreach (QueueItemDto item in queue)
        {
            int rowIdx = dgvQueue.Rows.Add(
                $"#{item.QueuePosition}",
                item.QueueNumber,
                item.FullName,
                UiHelpers.FormatCategory(item.HasAppointment, item.IsReturned),
                UiHelpers.FormatStatus(item.Status, item.StatusDisplay));

            if (item.Status == PatientStatus.DA_QUAY_LAI_P1)
            {
                dgvQueue.Rows[rowIdx].DefaultCellStyle.BackColor = Color.LemonChiffon;
            }
        }
    }

    private void SetCurrentPatient(QueueItemDto? patient)
    {
        _currentPatient = patient;
        if (patient is null)
        {
            lblCurrentPatient.Text = "Chưa có bệnh nhân đang khám";
            lstCurrentResults.Items.Clear();
            lstPastEndoscopy.Items.Clear();
            lstPastAudiometry.Items.Clear();
            lstPastPrescriptions.Items.Clear();
            ClearPreview();
            return;
        }

        lblCurrentPatient.Text = $"Đang khám: STT #{patient.QueueNumber} — {patient.FullName} ({patient.PatientCode}) | Visit: {patient.VisitId}";
    }

    private async Task LoadHistoryAsync(string patientCode, string visitId)
    {
        try
        {
            CommandResponse res = await _client.SendCommandAsync(
                ClinicActions.GetPatientHistory,
                new GetPatientHistoryPayload(patientCode, visitId));

            if (!res.Ok || res.Data is null || IsDisposed)
            {
                return;
            }

            PatientHistoryResult? history = res.Data.Value.Deserialize<PatientHistoryResult>(FrameCodec.JsonOptions);
            if (history is null)
            {
                return;
            }

            FillDiagnosticList(lstCurrentResults, history.CurrentVisitResults);
            FillDiagnosticList(lstPastEndoscopy, history.PastEndoscopies);
            FillDiagnosticList(lstPastAudiometry, history.PastAudiometries);

            lstPastPrescriptions.Items.Clear();
            foreach (PrescriptionRecordDto rx in history.PastPrescriptions)
            {
                string nextInfo = string.IsNullOrWhiteSpace(rx.NextVisitOrderRoom) ? string.Empty : $" | Chỉ định: {rx.NextVisitOrderRoom}";
                lstPastPrescriptions.Items.Add($"[{rx.CreatedAtUtc.ToLocalTime():dd/MM HH:mm}] {rx.Medications}{nextInfo}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Lịch sử lỗi] {ex.Message}");
        }
    }

    private static void FillDiagnosticList(ListBox listBox, List<DiagnosticRecordDto> records)
    {
        listBox.Items.Clear();
        foreach (DiagnosticRecordDto r in records)
        {
            string desc = string.IsNullOrWhiteSpace(r.Description) ? (r.FileName ?? "(Không có mô tả)") : r.Description;
            listBox.Items.Add(new DiagnosticListItem(r, $"[{r.PerformedAtUtc.ToLocalTime():dd/MM HH:mm:ss}] {r.Category}: {desc}"));
        }
    }

    private void HandleDiagnosticSelected(ListBox listBox)
    {
        if (listBox.SelectedItem is DiagnosticListItem item)
        {
            _ = LoadDiagnosticImageAsync(item.Record);
        }
    }

    private async Task LoadDiagnosticImageAsync(DiagnosticRecordDto record)
    {
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageLoadCts = new CancellationTokenSource();
        CancellationToken token = _imageLoadCts.Token;

        if (string.IsNullOrWhiteSpace(record.FileId))
        {
            ClearPreview("Mục này không có tệp ảnh đính kèm.");
            return;
        }

        try
        {
            prgImageLoad.Value = 0;
            lblImageMeta.Text = $"Đang tải ảnh ({record.FileName ?? record.FileId})...";
            btnOpenFullImage.Enabled = false;

            if (!_imageCache.TryGetValue(record.FileId, out DownloadedFile? file))
            {
                var progress = new Progress<double>(pct =>
                {
                    if (!IsDisposed)
                    {
                        prgImageLoad.Value = Math.Clamp((int)Math.Round(pct), 0, 100);
                    }
                });

                file = await _client.DownloadFileAsync(record.FileId, progress, token);
                _imageCache[record.FileId] = file;
            }
            else
            {
                prgImageLoad.Value = 100;
            }

            // Decode bitmap off UI thread to keep "Gọi số tiếp theo" responsive (D6).
            Bitmap bmp = await Task.Run(() => UiHelpers.DecodeBitmapCopy(file.Bytes), token);
            if (token.IsCancellationRequested || IsDisposed)
            {
                bmp.Dispose();
                return;
            }

            Image? old = picPreview.Image;
            picPreview.Image = bmp;
            old?.Dispose();

            _currentDownloadedFile = file;
            btnOpenFullImage.Enabled = true;
            lblImageMeta.Text = $"{file.FileName} | TG: {record.PerformedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} | SHA-256: {file.Sha256[..16]}...";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearPreview($"Không tải được ảnh: {ex.Message}");
        }
    }

    private void OpenFullImageModal()
    {
        if (_currentDownloadedFile is null)
        {
            return;
        }

        using var form = new Form
        {
            Text = $"Ảnh gốc — {_currentDownloadedFile.FileName}",
            Size = new Size(900, 680),
            StartPosition = FormStartPosition.CenterParent
        };
        using var bmp = UiHelpers.DecodeBitmapCopy(_currentDownloadedFile.Bytes);
        var pic = new PictureBox { Dock = DockStyle.Fill, Image = bmp, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
        var txtSha = new TextBox { Dock = DockStyle.Bottom, ReadOnly = true, Text = $"SHA-256: {_currentDownloadedFile.Sha256}" };
        form.Controls.Add(pic);
        form.Controls.Add(txtSha);
        form.ShowDialog(this);
    }

    private void ClearPreview(string message = "Chọn mục kết quả để xem ảnh.")
    {
        Image? old = picPreview.Image;
        picPreview.Image = null;
        old?.Dispose();
        _currentDownloadedFile = null;
        btnOpenFullImage.Enabled = false;
        prgImageLoad.Value = 0;
        lblImageMeta.Text = message;
    }

    private void ShowRejection(string actionName, string? errorCode, string? message, bool showPopup)
    {
        string text = $"[{errorCode ?? "REJECTED"}] {message ?? "Yêu cầu bị từ chối."}";
        lblErrorBanner.Text = $"{actionName}: {text}";
        lblErrorBanner.Visible = true;
        AppendLog($"[TỪ CHỐI] {actionName}: {text}");
        if (showPopup)
        {
            MessageBox.Show(this, text, $"{actionName} bị từ chối", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ClearErrorBanner()
    {
        lblErrorBanner.Visible = false;
        lblErrorBanner.Text = string.Empty;
    }

    private void OnConnectionStateChanged(bool connected, string message)
    {
        UiHelpers.SafeUiInvoke(this, () =>
        {
            lblConnStatus.ForeColor = connected ? Color.DarkGreen : Color.DarkOrange;
            lblConnStatus.Text = $"Trạng thái: {message}";
            AppendLog(message);

            if (connected && _serverSupportsFullState)
            {
                _ = SyncStateAsync();
            }
        });
    }

    private void OnServerEventReceived(ServerEvent evt)
    {
        UiHelpers.SafeUiInvoke(this, () =>
        {
            if (evt.EventType is ProtocolEvents.PatientRegistered or ProtocolEvents.NextCalled or ProtocolEvents.FileUploaded
                or ClinicEvents.QueueUpdated or ClinicEvents.PatientStatusChanged)
            {
                if (_serverSupportsFullState)
                {
                    _ = SyncStateAsync();
                }
            }
        });
    }

    private void AppendLog(string text) =>
        txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");

    private sealed record DiagnosticListItem(DiagnosticRecordDto Record, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record NextOrderOption(string? RoomCode, string Label)
    {
        public override string ToString() => Label;
    }
}
