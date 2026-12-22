using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Client;

/// <summary>
/// Shared asynchronous TCP client for all ENT Clinic desktop windows (F4 &amp; F5).
/// Supports custom length-prefixed framing on raw <see cref="TcpClient"/>, auto-reconnect (D4),
/// idempotent command retry &amp; click coalescing (D5), and 64KB chunked file upload/download (D6).
/// </summary>
public sealed class NetClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResponse>> _pending = new();
    private readonly ConcurrentDictionary<string, Task<CommandResponse>> _idempotentInFlight = new();
    private readonly object _signalLock = new();
    private readonly CancellationTokenSource _lifetimeCts = new();

    private TaskCompletionSource _connectedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpClient? _tcpClient;
    private volatile NetworkStream? _stream;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private string _host = "127.0.0.1";
    private int _port = 5000;
    private volatile bool _userDisconnected;
    private volatile bool _isConnected;
    private int _reconnecting;
    private int _hasConnectedOnce;

    /// <summary>Logical identifier of this client window (e.g., RECEPTION-1, ROOM-1, ROOM-3).</summary>
    public string ClientId { get; }

    /// <summary>Delay between automatic reconnect attempts in milliseconds.</summary>
    public int ReconnectDelayMs { get; set; } = 600;

    /// <summary>Timeout for establishing a TCP connection.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Default per-command timeout to detect half-open TCP sockets quickly.</summary>
    public TimeSpan DefaultCommandTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Whether the underlying TCP socket is currently connected.</summary>
    public bool IsConnected => _isConnected && _tcpClient is { Connected: true } && _stream is not null;

    /// <summary>Raised when the server pushes a broadcast event (<see cref="MsgType.Event"/>).</summary>
    public event Action<ServerEvent>? EventReceived;

    /// <summary>Raised when the connection state changes.</summary>
    public event Action<bool, string>? ConnectionStateChanged;

    /// <summary>Raised when the client reconnects after a previous connection was established.</summary>
    public event Action? Reconnected;

    public NetClient(string clientId)
    {
        ClientId = string.IsNullOrWhiteSpace(clientId) ? $"CLIENT-{Guid.NewGuid():N}" : clientId;
    }

    public async Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _host = host;
            _port = port;
            // Suppress reconnect while intentionally replacing the existing socket.
            _userDisconnected = true;
            await CloseSocketOnlyAsync().ConfigureAwait(false);
            _userDisconnected = false;

            var tcp = new TcpClient { NoDelay = true };
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeout);

            try
            {
                await tcp.ConnectAsync(_host, _port, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                tcp.Dispose();
                throw new TimeoutException($"Kết nối tới {_host}:{_port} quá thời gian ({ConnectTimeout.TotalSeconds:0.#}s).");
            }
            catch
            {
                tcp.Dispose();
                throw;
            }

            _tcpClient = tcp;
            _stream = tcp.GetStream();
            _isConnected = true;
            _receiveCts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);

            bool isReconnect = Interlocked.Exchange(ref _hasConnectedOnce, 1) == 1;
            lock (_signalLock)
            {
                _connectedSignal.TrySetResult();
            }

            ConnectionStateChanged?.Invoke(true, $"Đã kết nối {_host}:{_port}");
            if (isReconnect)
            {
                Reconnected?.Invoke();
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Attempts initial connection and seamlessly falls back to background auto-reconnect on transient network failure.
    /// </summary>
    public async Task ConnectWithAutoReconnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        _host = host;
        _port = port;
        _userDisconnected = false;

        try
        {
            await ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
        {
            ConnectionStateChanged?.Invoke(false, "Chưa kết nối được Server — đang tự động thử lại...");
            StartAutoReconnectIfNeeded();
        }
    }

    public async Task DisconnectAsync()
    {
        _userDisconnected = true;
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseSocketOnlyAsync().ConfigureAwait(false);
            ConnectionStateChanged?.Invoke(false, "Đã ngắt kết nối");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Sends a command frame (<see cref="MsgType.Command"/>) with a caller-provided or generated
    /// <c>client_request_id</c> using <see cref="DefaultCommandTimeout"/>.
    /// </summary>
    public Task<CommandResponse> SendCommandAsync(
        string action,
        object? data = null,
        string? clientRequestId = null,
        CancellationToken cancellationToken = default) =>
        SendCommandAsync(action, data, clientRequestId, DefaultCommandTimeout, cancellationToken);

    /// <summary>
    /// Sends a command frame (<see cref="MsgType.Command"/>) with an explicit timeout to break out of half-open sockets.
    /// </summary>
    public async Task<CommandResponse> SendCommandAsync(
        string action,
        object? data,
        string? clientRequestId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        NetworkStream? activeStream = _stream;
        if (!IsConnected || activeStream is null)
        {
            throw new InvalidOperationException("Chưa kết nối tới Server.");
        }

        string reqId = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId;
        JsonElement? jsonData = data is null ? null : JsonSerializer.SerializeToElement(data, FrameCodec.JsonOptions);
        var request = new CommandRequest(reqId, action, ClientId, jsonData);

        var tcs = new TaskCompletionSource<CommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(reqId, tcs))
        {
            throw new InvalidOperationException($"A request with clientRequestId '{reqId}' is already in flight.");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout);

        try
        {
            PacketFrame frame = FrameCodec.CreateJsonFrame(MsgType.Command, request);
            await WriteFrameAsync(activeStream, frame, linkedCts.Token).ConfigureAwait(false);

            using CancellationTokenRegistration reg = linkedCts.Token.Register(() => tcs.TrySetCanceled(linkedCts.Token));
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            DropBrokenSocket(activeStream);
            throw new TimeoutException($"Hết thời gian chờ phản hồi lệnh {action}.");
        }
        finally
        {
            _pending.TryRemove(reqId, out _);
        }
    }

    /// <summary>
    /// Sends an idempotent command (D5): coalesces repeated calls sharing the same <paramref name="clientRequestId"/>
    /// and automatically retries across disconnects/crashes until the Server acknowledges it.
    /// </summary>
    public Task<CommandResponse> SendIdempotentCommandAsync(
        string action,
        object? data,
        string clientRequestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);

        Task<CommandResponse> sharedTask = _idempotentInFlight.GetOrAdd(
            clientRequestId,
            id => ExecuteIdempotentLoopAsync(action, data, id));

        return cancellationToken.CanBeCanceled ? sharedTask.WaitAsync(cancellationToken) : sharedTask;
    }

    private async Task<CommandResponse> ExecuteIdempotentLoopAsync(string action, object? data, string reqId)
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                if (!IsConnected)
                {
                    StartAutoReconnectIfNeeded();
                    await WaitForConnectedAsync(_lifetimeCts.Token).ConfigureAwait(false);
                }

                try
                {
                    return await SendCommandAsync(action, data, reqId, TimeSpan.FromSeconds(4), _lifetimeCts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                    if (_lifetimeCts.IsCancellationRequested)
                    {
                        throw;
                    }

                    await Task.Delay(250, _lifetimeCts.Token).ConfigureAwait(false);
                }
            }

            throw new OperationCanceledException(_lifetimeCts.Token);
        }
        finally
        {
            _idempotentInFlight.TryRemove(reqId, out _);
        }
    }

    /// <summary>
    /// Uploads a file asynchronously in 64KB chunks (<see cref="MsgType.FileChunk"/>) with SHA-256 verification.
    /// </summary>
    public async Task<FileUploadResult> UploadFileAsync(
        string filePath,
        string visitId,
        string fileCategory = "endoscopy",
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Không tìm thấy tệp cần tải lên.", filePath);
        }

        var fileInfo = new FileInfo(filePath);
        string sha256 = await Sha256Helper.ComputeFileHexAsync(filePath, cancellationToken).ConfigureAwait(false);
        string requestId = Guid.NewGuid().ToString("N");
        int totalChunks = (int)((fileInfo.Length + FileChunkPacket.DefaultChunkSize - 1) / FileChunkPacket.DefaultChunkSize);
        if (totalChunks == 0)
        {
            throw new InvalidOperationException("Không thể tải lên tệp rỗng (0 byte).");
        }

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: FileChunkPacket.DefaultChunkSize,
            useAsync: true);

        byte[] buffer = new byte[FileChunkPacket.DefaultChunkSize];
        FileUploadResult? finalFile = null;

        for (int chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
        {
            int bytesRead = 0;
            while (bytesRead < buffer.Length)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(bytesRead, buffer.Length - bytesRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bytesRead += read;
            }

            byte[] slice = bytesRead == buffer.Length ? buffer.ToArray() : buffer[..bytesRead];

            var chunk = new FileChunkPacket(
                RequestId: requestId,
                VisitId: visitId,
                FileName: fileInfo.Name,
                FileCategory: fileCategory,
                ChunkIndex: chunkIndex,
                TotalChunks: totalChunks,
                TotalSize: fileInfo.Length,
                Sha256: sha256,
                Data: slice);

            var tcs = new TaskCompletionSource<CommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = tcs;

            try
            {
                NetworkStream stream = _stream ?? throw new InvalidOperationException("Chưa kết nối tới Server.");
                await WriteFrameAsync(stream, new PacketFrame(MsgType.FileChunk, chunk.ToPayload()), cancellationToken)
                    .ConfigureAwait(false);

                using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
                CommandResponse ack = await tcs.Task.ConfigureAwait(false);
                if (!ack.Ok || ack.Data is null)
                {
                    throw new IOException($"Tải chunk {chunkIndex + 1}/{totalChunks} thất bại: [{ack.ErrorCode}] {ack.ErrorMessage}");
                }

                ChunkAckResult chunkAck = ack.Data.Value.Deserialize<ChunkAckResult>(FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Phản hồi chunk không hợp lệ.");

                progress?.Report((double)(chunkIndex + 1) / totalChunks * 100.0);
                if (chunkAck.Completed)
                {
                    finalFile = chunkAck.File;
                }
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
            }
        }

        return finalFile ?? throw new IOException("Upload kết thúc nhưng Server chưa trả về metadata tệp hoàn chỉnh.");
    }

    /// <summary>
    /// Downloads a medical file asynchronously in chunks and verifies its raw bytes against SHA-256 (D6).
    /// </summary>
    public async Task<DownloadedFile> DownloadFileAsync(
        string fileId,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        using var ms = new MemoryStream();
        int chunkIndex = 0;
        int totalChunks = int.MaxValue;
        string fileName = $"{fileId}.bin";
        string expectedSha = string.Empty;

        while (chunkIndex < totalChunks)
        {
            CommandResponse res = await SendCommandAsync(
                ClinicActions.DownloadFileChunk,
                new DownloadFileChunkPayload(fileId, chunkIndex),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!res.Ok || res.Data is null)
            {
                throw new IOException($"Tải file thất bại tại chunk {chunkIndex}: [{res.ErrorCode}] {res.ErrorMessage}");
            }

            DownloadFileChunkResult chunk = res.Data.Value.Deserialize<DownloadFileChunkResult>(FrameCodec.JsonOptions)
                ?? throw new InvalidDataException("Dữ liệu chunk tải về không hợp lệ.");

            if (chunk.TotalChunks <= 0 || chunk.ChunkIndex != chunkIndex)
            {
                throw new InvalidDataException($"Chunk không khớp thứ tự (mong đợi {chunkIndex}, nhận {chunk.ChunkIndex}).");
            }

            totalChunks = chunk.TotalChunks;
            if (!string.IsNullOrWhiteSpace(chunk.FileName))
            {
                fileName = chunk.FileName;
            }
            expectedSha = chunk.Sha256;

            byte[] rawChunk = Convert.FromBase64String(chunk.DataBase64);
            await ms.WriteAsync(rawChunk, cancellationToken).ConfigureAwait(false);
            progress?.Report((double)(chunkIndex + 1) / totalChunks * 100.0);
            chunkIndex++;
        }

        byte[] allBytes = ms.ToArray();
        string actualSha = Sha256Helper.ComputeHex(allBytes);
        if (string.IsNullOrWhiteSpace(expectedSha) ||
            !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SHA-256 tệp tải về không khớp (expected {expectedSha}, actual {actualSha}).");
        }

        return new DownloadedFile(fileId, fileName, allBytes, actualSha);
    }

    private async Task WriteFrameAsync(NetworkStream stream, PacketFrame frame, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await FrameCodec.WriteFrameAsync(stream, frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        NetworkStream? stream = _stream;
        TcpClient? tcp = _tcpClient;
        if (stream is null)
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                PacketFrame? frame = await FrameCodec.ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                switch (frame.MsgType)
                {
                    case MsgType.Response:
                        CommandResponse response = FrameCodec.DeserializeJson<CommandResponse>(frame);
                        if (_pending.TryRemove(response.ClientRequestId, out TaskCompletionSource<CommandResponse>? tcs))
                        {
                            tcs.TrySetResult(response);
                        }
                        break;

                    case MsgType.Event:
                        ServerEvent evt = FrameCodec.DeserializeJson<ServerEvent>(frame);
                        EventReceived?.Invoke(evt);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FailAllPending(ex);
        }
        finally
        {
            if (ReferenceEquals(_stream, stream))
            {
                _isConnected = false;
                ResetConnectedSignal();
                SafeDisposeSocket(stream, tcp);
                _stream = null;
                _tcpClient = null;
            }

            FailAllPending(new IOException("Mất kết nối tới Server."));
            if (!_userDisconnected && !_lifetimeCts.IsCancellationRequested)
            {
                ConnectionStateChanged?.Invoke(false, "Mất kết nối tới Server — đang thử kết nối lại...");
                StartAutoReconnectIfNeeded();
            }
        }
    }

    private void StartAutoReconnectIfNeeded()
    {
        if (!_userDisconnected && !_lifetimeCts.IsCancellationRequested &&
            Interlocked.CompareExchange(ref _reconnecting, 1, 0) == 0)
        {
            _ = Task.Run(() => AutoReconnectAsync(_lifetimeCts.Token), CancellationToken.None);
        }
    }

    private async Task AutoReconnectAsync(CancellationToken lifetimeToken)
    {
        try
        {
            while (!_userDisconnected && !lifetimeToken.IsCancellationRequested && !IsConnected)
            {
                try
                {
                    await Task.Delay(ReconnectDelayMs, lifetimeToken).ConfigureAwait(false);
                    if (_userDisconnected || lifetimeToken.IsCancellationRequested)
                    {
                        return;
                    }

                    await ConnectAsync(_host, _port, lifetimeToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested || _userDisconnected)
                {
                    return;
                }
                catch
                {
                    // Continue retry loop until connected or explicitly disconnected.
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    private Task WaitForConnectedAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_signalLock)
        {
            if (IsConnected)
            {
                return Task.CompletedTask;
            }
            waitTask = _connectedSignal.Task;
        }

        return waitTask.WaitAsync(cancellationToken);
    }

    private void ResetConnectedSignal()
    {
        lock (_signalLock)
        {
            if (_connectedSignal.Task.IsCompleted)
            {
                _connectedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void DropBrokenSocket(NetworkStream expectedStream)
    {
        if (!ReferenceEquals(_stream, expectedStream))
        {
            return;
        }

        _isConnected = false;
        ResetConnectedSignal();
        SafeDisposeSocket(expectedStream, _tcpClient);
    }

    private static void SafeDisposeSocket(NetworkStream? stream, TcpClient? tcp)
    {
        try { stream?.Dispose(); } catch { }
        try { tcp?.Dispose(); } catch { }
    }

    private void FailAllPending(Exception exception)
    {
        foreach (KeyValuePair<string, TaskCompletionSource<CommandResponse>> entry in _pending)
        {
            if (_pending.TryRemove(entry.Key, out TaskCompletionSource<CommandResponse>? tcs))
            {
                tcs.TrySetException(exception);
            }
        }
    }

    private async Task CloseSocketOnlyAsync()
    {
        _isConnected = false;
        ResetConnectedSignal();

        if (_receiveCts is not null)
        {
            await _receiveCts.CancelAsync().ConfigureAwait(false);
            _receiveCts.Dispose();
            _receiveCts = null;
        }

        SafeDisposeSocket(_stream, _tcpClient);
        _stream = null;
        _tcpClient = null;

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore socket teardown errors.
            }
            _receiveTask = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        await DisconnectAsync().ConfigureAwait(false);
        _lifetimeCts.Dispose();
        _writeLock.Dispose();
        _connectLock.Dispose();
    }
}
