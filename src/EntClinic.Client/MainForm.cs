using EntClinic.Protocol;

namespace EntClinic.Client;

public partial class MainForm : Form
{
    private int _receptionSeq;
    private int _room1Seq;

    public MainForm()
    {
        InitializeComponent();
    }

    private string ServerHost => txtHost.Text.Trim();
    private int ServerPort => (int)numPort.Value;

    private async void btnPing_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ServerHost))
        {
            MessageBox.Show(this, "Vui lòng nhập Server IP.", "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        btnPing.Enabled = false;
        try
        {
            await using var pingClient = new NetClient($"LAUNCHER-{Environment.MachineName}");
            await pingClient.ConnectAsync(ServerHost, ServerPort);
            CommandResponse res = await pingClient.SendCommandAsync(ProtocolActions.Ping);
            AppendLog(res.Ok
                ? $"[PING OK] {ServerHost}:{ServerPort} -> {res.Data}"
                : $"[PING ERR] [{res.ErrorCode}] {res.ErrorMessage}");
        }
        catch (Exception ex)
        {
            AppendLog($"[PING FAIL] {ServerHost}:{ServerPort} -> {ex.Message}");
        }
        finally
        {
            if (!IsDisposed)
            {
                btnPing.Enabled = true;
            }
        }
    }

    private void btnOpenReception_Click(object? sender, EventArgs e)
    {
        string id = $"RECEPTION-{++_receptionSeq}";
        LaunchWindow(new ReceptionForm(ServerHost, ServerPort, id), id);
    }

    private void btnOpenRoom1_Click(object? sender, EventArgs e)
    {
        string id = $"ROOM1-{++_room1Seq}";
        LaunchWindow(new Room1Form(ServerHost, ServerPort, id), id);
    }

    private void btnOpenRoom2_Click(object? sender, EventArgs e) =>
        LaunchWindow(new F5.Room2AudiometryForm(ServerHost, ServerPort), "ROOM2-AUDIO");
    private void btnOpenRoom3_Click(object? sender, EventArgs e) =>
        LaunchWindow(new F5.Room3EndoscopyForm(ServerHost, ServerPort), "ROOM3-ENDO");
    private void btnOpenPharmacy_Click(object? sender, EventArgs e) =>
        LaunchWindow(new F5.Room4PharmacyForm(ServerHost, ServerPort), "ROOM4-PHARMACY");

    private void LaunchWindow(Form form, string id)
    {
        if (string.IsNullOrWhiteSpace(ServerHost))
        {
            form.Dispose();
            MessageBox.Show(this, "Vui lòng nhập Server IP trước khi mở cửa sổ.", "Thiếu IP", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        form.Show(this);
        AppendLog($"Đã mở cửa sổ {id} -> {ServerHost}:{ServerPort}");
    }

    private void ShowF5Placeholder(string title)
    {
        MessageBox.Show(
            this,
            $"Chỗ gắn sẵn cho thành viên F5: {title}.\nSử dụng chung NetClient và Server IP:Port từ Launcher này.",
            "F5 Slot Ready",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void AppendLog(string text) =>
        txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
}
