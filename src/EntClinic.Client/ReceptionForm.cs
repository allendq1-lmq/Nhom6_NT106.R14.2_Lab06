using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Client;

/// <summary>
/// Cửa sổ Quầy nhận bệnh (F4): đăng ký BN cũ/mới, hỗ trợ idempotency D5 (bấm nhiều lần khi rớt mạng &amp; batch 10 BN),
/// và theo dõi hàng chờ toàn phòng khám real-time (D1, D2, D3, D4, D7).
/// </summary>
public sealed class ReceptionForm : Form
{
    private readonly string _host;
    private readonly int _port;
    private readonly NetClient _client;
    private readonly List<QueueItemDto> _allPatients = [];
    private readonly List<PatientSummaryDto> _searchResults = [];

    private string _activeRequestId = Guid.NewGuid().ToString("N");
    private int _clickCount;
    private bool _suppressReset;
    private bool _serverSupportsFullState = true;

    private readonly Label lblConnStatus = new() { AutoSize = true, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Text = "Trạng thái: Đang kết nối..." };
    private readonly Button btnSync = new() { AutoSize = true, Text = "Đồng bộ lại" };

    private readonly TextBox txtSearchOld = new() { PlaceholderText = "Tìm mã BN hoặc họ tên..." };
    private readonly Button btnSearchOld = new() { AutoSize = true, Text = "Tìm BN cũ" };
    private readonly ListBox lstOldPatients = new() { Height = 85 };
    private readonly Label lblPendingAlert = new() { AutoSize = true, ForeColor = Color.DarkOrange, MaximumSize = new Size(340, 0) };

    private readonly TextBox txtPatientCode = new();
    private readonly TextBox txtFullName = new();
    private readonly CheckBox chkHasAppointment = new() { AutoSize = true, Text = "Có lịch hẹn trong giờ (D1)" };
    private readonly Label lblReqId = new() { AutoSize = true, ForeColor = Color.DimGray };
    private readonly Button btnNewPatient = new() { AutoSize = true, Text = "Hồ sơ mới" };
    private readonly Button btnRegister = new() { Height = 36, BackColor = Color.FromArgb(24, 119, 242), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Text = "Đăng ký khám" };
    private readonly Label lblLastResult = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), MaximumSize = new Size(340, 0), Text = "Chưa có lượt đăng ký nào." };

    private readonly Button btnRegister10 = new() { Height = 34, Text = "Đăng ký 10 bệnh nhân (D5)" };
    private readonly Label lblBatchStatus = new() { AutoSize = true, ForeColor = Color.Navy, Text = "Batch 10 BN: Sẵn sàng" };

    private readonly ComboBox cmbFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly Label lblTotalCount = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Text = "Tổng: 0" };
    private readonly DataGridView dgvPatients = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false
    };
    private readonly TextBox txtLog = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    public ReceptionForm(string host, int port, string clientId)
    {
        _host = host;
        _port = port;
        _client = new NetClient(clientId);

        Text = $"Quầy nhận bệnh — {clientId} ({host}:{port})";
        Size = new Size(1180, 720);
        MinimumSize = new Size(960, 600);
        StartPosition = FormStartPosition.CenterScreen;

        BuildLayout(clientId);
        BindEvents();
        ResetActiveRequest();
    }

    private void BuildLayout(string clientId)
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8), RowCount = 2, ColumnCount = 1 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var topBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 0, 0, 6) };
        topBar.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 5, 10, 0), Text = $"Quầy: {clientId}" });
        lblConnStatus.Margin = new Padding(0, 5, 14, 0);
        topBar.Controls.Add(lblConnStatus);
        topBar.Controls.Add(btnSync);

        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 370, FixedPanel = FixedPanel.Panel1 };

        // Left pane: registration & D3/D5 controls
        var leftPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(4), AutoScroll = true };
        leftPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var grpSearch = new GroupBox { Text = "1. Tìm hồ sơ bệnh nhân cũ (D3)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var searchLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        searchLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        searchLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        txtSearchOld.Dock = DockStyle.Fill;
        searchLayout.Controls.Add(txtSearchOld, 0, 0);
        searchLayout.Controls.Add(btnSearchOld, 1, 0);
        lstOldPatients.Dock = DockStyle.Fill;
        searchLayout.SetColumnSpan(lstOldPatients, 2);
        searchLayout.Controls.Add(lstOldPatients, 0, 1);
        searchLayout.SetColumnSpan(lblPendingAlert, 2);
        searchLayout.Controls.Add(lblPendingAlert, 0, 2);
        grpSearch.Controls.Add(searchLayout);

        var grpReg = new GroupBox { Text = "2. Đăng ký khám (D1, D5)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var regLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1 };
        regLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        txtPatientCode.Dock = DockStyle.Fill;
        txtFullName.Dock = DockStyle.Fill;
        btnRegister.Dock = DockStyle.Fill;
        btnRegister10.Dock = DockStyle.Fill;

        var reqRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        lblReqId.Margin = new Padding(0, 6, 8, 0);
        reqRow.Controls.Add(lblReqId);
        reqRow.Controls.Add(btnNewPatient);

        regLayout.Controls.Add(new Label { AutoSize = true, Text = "Mã bệnh nhân:" });
        regLayout.Controls.Add(txtPatientCode);
        regLayout.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 6, 0, 0), Text = "Họ và tên:" });
        regLayout.Controls.Add(txtFullName);
        regLayout.Controls.Add(chkHasAppointment);
        regLayout.Controls.Add(reqRow);
        regLayout.Controls.Add(btnRegister);
        regLayout.Controls.Add(lblLastResult);
        regLayout.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 10, 0, 2), Text = "Kiểm thử đồng thời D5:" });
        regLayout.Controls.Add(btnRegister10);
        regLayout.Controls.Add(lblBatchStatus);
        grpReg.Controls.Add(regLayout);

        leftPanel.Controls.Add(grpSearch);
        leftPanel.Controls.Add(grpReg);
        split.Panel1.Controls.Add(leftPanel);

        // Right pane: live clinic table + log
        var rightSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 420 };
        var listContainer = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        listContainer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        listContainer.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        cmbFilter.Items.Add(new FilterOption(null, "Tất cả trạng thái"));
        foreach (PatientStatus st in Enum.GetValues<PatientStatus>())
        {
            cmbFilter.Items.Add(new FilterOption(st, UiHelpers.FormatStatus(st)));
        }
        cmbFilter.SelectedIndex = 0;

        var filterBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        filterBar.Controls.Add(new Label { AutoSize = true, Margin = new Padding(0, 6, 6, 0), Text = "Lọc trạng thái:" });
        filterBar.Controls.Add(cmbFilter);
        lblTotalCount.Margin = new Padding(12, 6, 0, 0);
        filterBar.Controls.Add(lblTotalCount);

        dgvPatients.Columns.Add("colStt", "STT");
        dgvPatients.Columns.Add("colPos", "Vị trí (#)");
        dgvPatients.Columns.Add("colCode", "Mã BN");
        dgvPatients.Columns.Add("colName", "Họ tên");
        dgvPatients.Columns.Add("colType", "Loại");
        dgvPatients.Columns.Add("colRoom", "Phòng");
        dgvPatients.Columns.Add("colStatus", "Trạng thái");
        dgvPatients.Columns.Add("colTime", "Giờ ĐK");
        dgvPatients.Columns[0].FillWeight = 45;
        dgvPatients.Columns[1].FillWeight = 55;
        dgvPatients.Columns[2].FillWeight = 75;
        dgvPatients.Columns[3].FillWeight = 130;
        dgvPatients.Columns[4].FillWeight = 75;
        dgvPatients.Columns[5].FillWeight = 70;
        dgvPatients.Columns[6].FillWeight = 140;
        dgvPatients.Columns[7].FillWeight = 70;

        listContainer.Controls.Add(filterBar, 0, 0);
        listContainer.Controls.Add(dgvPatients, 0, 1);

        rightSplit.Panel1.Controls.Add(listContainer);
        rightSplit.Panel2.Controls.Add(txtLog);
        split.Panel2.Controls.Add(rightSplit);

        root.Controls.Add(topBar, 0, 0);
        root.Controls.Add(split, 0, 1);
        Controls.Add(root);
    }

    private void BindEvents()
    {
        _client.ConnectionStateChanged += OnConnectionStateChanged;
        _client.EventReceived += OnServerEventReceived;

        Shown += async (_, _) => await _client.ConnectWithAutoReconnectAsync(_host, _port);
        FormClosing += async (_, _) =>
        {
            _client.ConnectionStateChanged -= OnConnectionStateChanged;
            _client.EventReceived -= OnServerEventReceived;
            await _client.DisposeAsync();
        };

        btnSync.Click += async (_, _) => await SyncStateAsync();
        btnSearchOld.Click += async (_, _) => await SearchOldPatientsAsync();
        lstOldPatients.SelectedIndexChanged += (_, _) => ApplySelectedOldPatient();
        txtPatientCode.TextChanged += (_, _) =>
        {
            if (!_suppressReset)
            {
                ResetActiveRequest();
            }
        };
        btnNewPatient.Click += (_, _) => ClearForNewPatient();
        btnRegister.Click += async (_, _) => await RegisterSingleAsync();
        btnRegister10.Click += async (_, _) => await RegisterBatch10Async();
        cmbFilter.SelectedIndexChanged += (_, _) => RenderGrid();
    }

    private void ResetActiveRequest()
    {
        _activeRequestId = Guid.NewGuid().ToString("N");
        _clickCount = 0;
        lblReqId.Text = $"Req ID: {_activeRequestId[..8]}";
    }

    private void ClearForNewPatient()
    {
        _suppressReset = true;
        txtPatientCode.Clear();
        txtFullName.Clear();
        chkHasAppointment.Checked = false;
        lblPendingAlert.Text = string.Empty;
        _suppressReset = false;
        ResetActiveRequest();
        txtPatientCode.Focus();
    }

    private async Task SearchOldPatientsAsync()
    {
        string query = txtSearchOld.Text.Trim();
        try
        {
            CommandResponse res = await _client.SendCommandAsync(
                ClinicActions.SearchPatients,
                new SearchPatientsPayload(query));

            if (!res.Ok || res.Data is null)
            {
                AppendLog($"[Tìm BN cũ] [{res.ErrorCode}] {res.ErrorMessage}");
                return;
            }

            SearchPatientsResult? found = res.Data.Value.Deserialize<SearchPatientsResult>(FrameCodec.JsonOptions);
            _searchResults.Clear();
            lstOldPatients.Items.Clear();
            if (found is null)
            {
                return;
            }

            foreach (PatientSummaryDto p in found.Patients)
            {
                _searchResults.Add(p);
                string pending = string.IsNullOrWhiteSpace(p.PendingOrderRoom)
                    ? string.Empty
                    : $" [Chỉ định treo: {p.PendingOrderRoom}]";
                lstOldPatients.Items.Add($"{p.PatientCode} — {p.FullName}{pending}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Tìm BN cũ lỗi] {ex.Message}");
        }
    }

    private void ApplySelectedOldPatient()
    {
        int idx = lstOldPatients.SelectedIndex;
        if (idx < 0 || idx >= _searchResults.Count)
        {
            return;
        }

        PatientSummaryDto p = _searchResults[idx];
        _suppressReset = true;
        txtPatientCode.Text = p.PatientCode;
        txtFullName.Text = p.FullName;
        _suppressReset = false;

        lblPendingAlert.Text = string.IsNullOrWhiteSpace(p.PendingOrderRoom)
            ? "BN cũ: không có chỉ định treo."
            : $"Chú ý D3: Còn chỉ định treo vào thẳng {p.PendingOrderRoom} ({p.PendingOrderNote ?? "chưa thực hiện"}).";

        ResetActiveRequest();
    }

    private async Task RegisterSingleAsync()
    {
        string code = txtPatientCode.Text.Trim();
        string name = txtFullName.Text.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "Vui lòng nhập Mã bệnh nhân và Họ tên.", "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // D5 Part 1: giữ nguyên _activeRequestId qua các lần bấm khi rớt mạng, không báo lỗi & không khóa nút.
        string reqId = _activeRequestId;
        int clickNo = ++_clickCount;
        var payload = new RegisterPatientPayload(code, name, chkHasAppointment.Checked);

        lblLastResult.ForeColor = Color.DarkBlue;
        lblLastResult.Text = $"Lần #{clickNo}: Đang gửi / chờ mạng ({reqId[..8]})...";
        AppendLog($"[Lần {clickNo}] Gửi đăng ký {code} - {name} (req={reqId[..8]})...");

        CommandResponse res;
        try
        {
            res = await _client.SendIdempotentCommandAsync(ProtocolActions.RegisterPatient, payload, reqId);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (IsDisposed)
        {
            return;
        }

        if (!res.Ok || res.Data is null)
        {
            lblLastResult.ForeColor = Color.Firebrick;
            lblLastResult.Text = $"Từ chối: [{res.ErrorCode}] {res.ErrorMessage}";
            AppendLog($"[Lần {clickNo} ERR] [{res.ErrorCode}] {res.ErrorMessage}");
            return;
        }

        RegisterPatientResult reg = res.Data.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!;
        UpsertLocalRegistration(reg);

        lblLastResult.ForeColor = Color.DarkGreen;
        lblLastResult.Text = $"STT #{reg.QueueNumber} — {reg.FullName} — {UiHelpers.FormatStatus(reg.Status)}";
        AppendLog($"[Lần {clickNo} OK] STT #{reg.QueueNumber} ({reg.VisitId}) | {UiHelpers.FormatStatus(reg.Status)}{(res.IsDuplicate ? " [Trùng req - giữ đúng 1 STT]" : "")}");

        if (_serverSupportsFullState)
        {
            await SyncStateAsync();
        }
    }

    private async Task RegisterBatch10Async()
    {
        btnRegister10.Enabled = false;
        string stamp = DateTime.Now.ToString("HHmmss");
        int completed = 0;
        lblBatchStatus.Text = "Batch 10 BN: 0/10 đã xác nhận";
        AppendLog($"[D5 Batch] Bắt đầu gửi đồng thời 10 bệnh nhân ({stamp})...");

        try
        {
            var tasks = new List<Task>(10);
            for (int i = 1; i <= 10; i++)
            {
                string reqId = Guid.NewGuid().ToString("N");
                var payload = new RegisterPatientPayload(
                    PatientCode: $"{_client.ClientId}-{stamp}-{i:D2}",
                    FullName: $"BN Batch {_client.ClientId} #{i:D2}",
                    HasAppointment: i % 2 == 0);

                tasks.Add(SendBatchItemAsync(payload, reqId));
            }

            await Task.WhenAll(tasks);
            AppendLog("[D5 Batch] Hoàn tất 10/10 bệnh nhân!");

            if (_serverSupportsFullState)
            {
                await SyncStateAsync();
            }
        }
        finally
        {
            if (!IsDisposed)
            {
                btnRegister10.Enabled = true;
            }
        }

        async Task SendBatchItemAsync(RegisterPatientPayload payload, string reqId)
        {
            CommandResponse res;
            try
            {
                res = await _client.SendIdempotentCommandAsync(ProtocolActions.RegisterPatient, payload, reqId);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            int done = Interlocked.Increment(ref completed);
            UiHelpers.SafeUiInvoke(this, () =>
            {
                lblBatchStatus.Text = $"Batch 10 BN: {done}/10 đã xác nhận";
                if (res.Ok && res.Data is not null)
                {
                    RegisterPatientResult? r = res.Data.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions);
                    if (r is not null)
                    {
                        UpsertLocalRegistration(r);
                    }
                }
            });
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
                if (res.ErrorCode == ProtocolErrorCodes.UnknownAction)
                {
                    if (_serverSupportsFullState)
                    {
                        _serverSupportsFullState = false;
                        AppendLog("[Info] Server chưa tích hợp GET_CLINIC_STATE (đang dùng danh sách từ event PATIENT_REGISTERED).");
                    }
                }
                else
                {
                    AppendLog($"[Sync ERR] [{res.ErrorCode}] {res.ErrorMessage}");
                }
                return;
            }

            _serverSupportsFullState = true;
            ClinicStateResult? state = res.Data?.Deserialize<ClinicStateResult>(FrameCodec.JsonOptions);
            if (state is null)
            {
                return;
            }

            _allPatients.Clear();
            _allPatients.AddRange(state.AllPatients);
            RenderGrid();
        }
        catch (Exception ex)
        {
            AppendLog($"[Sync lỗi] {ex.Message}");
        }
    }

    private void UpsertLocalRegistration(RegisterPatientResult reg)
    {
        var dto = new QueueItemDto(
            QueueNumber: reg.QueueNumber,
            VisitId: reg.VisitId,
            PatientCode: reg.PatientCode,
            FullName: reg.FullName,
            HasAppointment: reg.HasAppointment,
            IsReturned: reg.Status == PatientStatus.DA_QUAY_LAI_P1,
            Status: reg.Status,
            QueuePosition: 0,
            RoomName: reg.Status switch
            {
                PatientStatus.CHO_PHONG_2 => "PHONG_2",
                PatientStatus.CHO_PHONG_3 => "PHONG_3",
                PatientStatus.CHO_QUAY_THUOC => "QUAY_THUOC",
                _ => "PHONG_1"
            },
            RegisteredAtUtc: reg.RegisteredAtUtc);

        int existingIdx = _allPatients.FindIndex(x => x.VisitId == dto.VisitId || x.QueueNumber == dto.QueueNumber);
        if (existingIdx >= 0)
        {
            _allPatients[existingIdx] = dto;
        }
        else
        {
            _allPatients.Add(dto);
        }

        RenderGrid();
    }

    private void RenderGrid()
    {
        PatientStatus? filter = (cmbFilter.SelectedItem as FilterOption)?.Status;
        IEnumerable<QueueItemDto> view = filter is null
            ? _allPatients
            : _allPatients.Where(x => x.Status == filter.Value);

        dgvPatients.Rows.Clear();
        int count = 0;
        foreach (QueueItemDto item in view)
        {
            count++;
            dgvPatients.Rows.Add(
                item.QueueNumber,
                item.QueuePosition > 0 ? $"#{item.QueuePosition}" : "-",
                item.PatientCode,
                item.FullName,
                UiHelpers.FormatCategory(item.HasAppointment, item.IsReturned),
                item.RoomName ?? "-",
                UiHelpers.FormatStatus(item.Status, item.StatusDisplay),
                item.RegisteredAtUtc == default ? "-" : item.RegisteredAtUtc.ToLocalTime().ToString("HH:mm:ss"));
        }

        lblTotalCount.Text = $"Tổng: {count} (Toàn buổi: {_allPatients.Count})";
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
            if (evt.EventType == ProtocolEvents.PatientRegistered && evt.Data is not null)
            {
                RegisterPatientResult? reg = evt.Data.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions);
                if (reg is not null)
                {
                    UpsertLocalRegistration(reg);
                    AppendLog($"[Event] Mới đăng ký STT #{reg.QueueNumber} — {reg.FullName}");
                }

                if (_serverSupportsFullState)
                {
                    _ = SyncStateAsync();
                }
            }
            else if (evt.EventType is ProtocolEvents.NextCalled or ClinicEvents.QueueUpdated or ClinicEvents.PatientStatusChanged or ProtocolEvents.FileUploaded)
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

    private sealed record FilterOption(PatientStatus? Status, string Label)
    {
        public override string ToString() => Label;
    }
}
