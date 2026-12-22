using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Client;

/// <summary>
/// Shared asynchronous TCP client for all ENT Clinic desktop windows (F4 &amp; F5).
/// Uses custom length-prefixed framing on raw <see cref="TcpClient"/> with auto-reconnect,
/// correlation-id request/response tracking, broadcast events, and 64KB chunked file uploads.
/// </summary>
public sealed class NetClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResponse>> _pending = new();

    private readonly CancellationTokenSource _lifetimeCts = new();
    private TcpClient? _tcpClient;
    private volatile NetworkStream? _stream;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private string _host = "127.0.0.1";
    private int _port = 5000;
    private volatile bool _userDisconnected;
    private int _reconnecting;

    /// <summary>Logical identifier of this client window (e.g., RECEPTION-1, ROOM-1, ROOM-3).</summary>
    public string ClientId { get; }

    /// <summary>Whether the underlying TCP socket is currently connected.</summary>
    public bool IsConnected => _tcpClient is { Connected: true } && _stream is not null;

    /// <summary>Raised when the server pushes a broadcast event (<see cref="MsgType.Event"/>).</summary>
    public event Action<ServerEvent>? EventReceived;

    /// <summary>Raised when the connection state changes.</summary>
    public event Action<bool, string>? ConnectionStateChanged;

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
            await tcp.ConnectAsync(_host, _port, cancellationToken).ConfigureAwait(false);

            _tcpClient = tcp;
            _stream = tcp.GetStream();
            _receiveCts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);

            ConnectionStateChanged?.Invoke(true, $"Đã kết nối {_host}:{_port}");
        }
        finally
        {
            _connectLock.Release();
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
    /// <c>client_request_id</c> for idempotent retries (D5).
    /// </summary>
    public async Task<CommandResponse> SendCommandAsync(
        string action,
        object? data = null,
        string? clientRequestId = null,
        CancellationToken cancellationToken = default)
    {
        string reqId = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId;
        JsonElement? jsonData = data is null ? null : JsonSerializer.SerializeToElement(data, FrameCodec.JsonOptions);
        var request = new CommandRequest(reqId, action, ClientId, jsonData);

        var tcs = new TaskCompletionSource<CommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(reqId, tcs))
        {
            throw new InvalidOperationException($"A request with clientRequestId '{reqId}' is already in flight.");
        }

        try
        {
            PacketFrame frame = FrameCodec.CreateJsonFrame(MsgType.Command, request);
            await WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);

            using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(reqId, out _);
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
                await WriteFrameAsync(new PacketFrame(MsgType.FileChunk, chunk.ToPayload()), cancellationToken)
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

    private async Task WriteFrameAsync(PacketFrame frame, CancellationToken cancellationToken)
    {
        NetworkStream stream = _stream ?? throw new InvalidOperationException("Chưa kết nối tới Server.");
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
            FailAllPending(new IOException("Mất kết nối tới Server."));
            if (!_userDisconnected && !_lifetimeCts.IsCancellationRequested)
            {
                ConnectionStateChanged?.Invoke(false, "Mất kết nối tới Server — đang thử kết nối lại...");
                if (Interlocked.CompareExchange(ref _reconnecting, 1, 0) == 0)
                {
                    _ = Task.Run(() => AutoReconnectAsync(_lifetimeCts.Token), CancellationToken.None);
                }
            }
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
                    await Task.Delay(2000, lifetimeToken).ConfigureAwait(false);
                    if (_userDisconnected || lifetimeToken.IsCancellationRequested)
                    {
                        return;
                    }

                    await ConnectAsync(_host, _port, lifetimeToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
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
        if (_receiveCts is not null)
        {
            await _receiveCts.CancelAsync().ConfigureAwait(false);
            _receiveCts.Dispose();
            _receiveCts = null;
        }

        _stream?.Dispose();
        _stream = null;

        _tcpClient?.Dispose();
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
