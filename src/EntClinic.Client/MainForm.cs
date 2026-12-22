using EntClinic.Protocol;

namespace EntClinic.Client;

public partial class MainForm : Form
{
    private readonly NetClient _client = new($"CLIENT-{Environment.MachineName}");

    public MainForm()
    {
        InitializeComponent();
        _client.ConnectionStateChanged += OnConnectionStateChanged;
        _client.EventReceived += OnServerEventReceived;
    }

    private async void btnConnect_Click(object? sender, EventArgs e)
    {
        await ToggleConnectionAsync();
    }

    private async void btnPing_Click(object? sender, EventArgs e)
    {
        await SendPingAsync();
    }

    private async void btnUpload_Click(object? sender, EventArgs e)
    {
        await UploadSelectedFileAsync();
    }

    private async void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        _client.ConnectionStateChanged -= OnConnectionStateChanged;
        _client.EventReceived -= OnServerEventReceived;
        await _client.DisposeAsync();
    }

    private async Task ToggleConnectionAsync()
    {
        btnConnect.Enabled = false;
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync();
            }
            else
            {
                string host = txtHost.Text.Trim();
                int port = (int)numPort.Value;
                await _client.ConnectAsync(host, port);
                AppendLog($"Đã kết nối thành công tới {host}:{port}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Lỗi kết nối: {ex.Message}");
        }
        finally
        {
            if (!IsDisposed)
            {
                btnConnect.Enabled = true;
                UpdateActionButtons(_client.IsConnected);
            }
        }
    }

    private async Task SendPingAsync()
    {
        btnPing.Enabled = false;
        try
        {
            string reqId = Guid.NewGuid().ToString("N");
            CommandResponse res = await _client.SendCommandAsync(ProtocolActions.Ping, clientRequestId: reqId);
            AppendLog(res.Ok
                ? $"[PING OK] req={reqId[..8]} data={res.Data}"
                : $"[PING ERR] [{res.ErrorCode}] {res.ErrorMessage}");
        }
        catch (Exception ex)
        {
            AppendLog($"Lỗi gửi PING: {ex.Message}");
        }
        finally
        {
            if (!IsDisposed)
            {
                btnPing.Enabled = _client.IsConnected;
            }
        }
    }

    private async Task UploadSelectedFileAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Chọn tệp ảnh nội soi / thính lực đồ",
            Filter = "All files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        btnUpload.Enabled = false;
        progressUpload.Value = 0;
        var progress = new Progress<double>(pct =>
        {
            if (!IsDisposed)
            {
                progressUpload.Value = Math.Clamp((int)Math.Round(pct), 0, 100);
            }
        });

        try
        {
            AppendLog($"Đang tải tệp: {Path.GetFileName(dialog.FileName)}...");
            FileUploadResult result = await _client.UploadFileAsync(
                dialog.FileName,
                visitId: "DEMO-VISIT",
                fileCategory: "endoscopy",
                progress: progress);
            AppendLog($"[UPLOAD OK] fileId={result.FileId} size={result.FileSize} sha256={result.Sha256}");
        }
        catch (Exception ex)
        {
            AppendLog($"Lỗi upload: {ex.Message}");
        }
        finally
        {
            if (!IsDisposed)
            {
                btnUpload.Enabled = _client.IsConnected;
            }
        }
    }

    private void OnConnectionStateChanged(bool connected, string message)
    {
        SafeUiInvoke(() =>
        {
            lblStatus.Text = $"Trạng thái: {message}";
            UpdateActionButtons(connected);
            AppendLog(message);
        });
    }

    private void OnServerEventReceived(ServerEvent evt)
    {
        SafeUiInvoke(() => AppendLog($"[EVENT {evt.EventType}] {evt.Data}"));
    }

    private void SafeUiInvoke(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                {
                    action();
                }
            });
        }
        catch (ObjectDisposedException)
        {
            // Form closing during background callback.
        }
        catch (InvalidOperationException)
        {
            // Handle destroyed between check and BeginInvoke.
        }
    }

    private void UpdateActionButtons(bool connected)
    {
        btnConnect.Text = connected ? "Ngắt kết nối" : "Kết nối";
        btnPing.Enabled = connected;
        btnUpload.Enabled = connected;
    }

    private void AppendLog(string text)
    {
        txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }
}
