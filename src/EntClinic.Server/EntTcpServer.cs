using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Server;

/// <summary>
/// Asynchronous raw TCP server using custom Big-Endian length-prefixed framing.
/// Supports 5+ concurrent LAN clients, real-time broadcasting, idempotent command handling,
/// and non-blocking chunked file uploads.
/// </summary>
public sealed class EntTcpServer : IAsyncDisposable
{
    private readonly ServerOptions _options;
    private readonly IClinicRepository _repository;
    private readonly FileTransferManager _fileTransfers;
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new();
    private readonly SemaphoreSlim _chunkConcurrency = new(8, 8);
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    public int BoundPort { get; private set; }
    public int ConnectedClientCount => _clients.Count;

    public EntTcpServer(ServerOptions options, IClinicRepository repository)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _fileTransfers = new FileTransferManager(options.StorageDirectory, options.MaxUploadFileSize, repository);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("Server is already running.");
        }

        _listener = new TcpListener(_options.BindAddress, _options.Port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Broadcasts an event frame (<see cref="MsgType.Event"/>) to all active clients concurrently.
    /// Disconnected or broken clients are removed automatically without affecting healthy sessions.
    /// </summary>
    public async Task BroadcastEventAsync(ServerEvent serverEvent, CancellationToken cancellationToken = default)
    {
        byte[] encoded = FrameCodec.Encode(FrameCodec.CreateJsonFrame(MsgType.Event, serverEvent));
        var tasks = new List<Task>(_clients.Count);

        foreach (KeyValuePair<string, ClientSession> entry in _clients)
        {
            tasks.Add(SendOrRemoveAsync(entry.Key, entry.Value, encoded, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendOrRemoveAsync(string sessionId, ClientSession session, byte[] encodedFrame, CancellationToken cancellationToken)
    {
        try
        {
            await session.SendRawFrameAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            RemoveAndDisposeClient(sessionId);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            tcpClient.NoDelay = true;
            string sessionId = Guid.NewGuid().ToString("N");
            var session = new ClientSession(sessionId, tcpClient);
            _clients[sessionId] = session;

            _ = Task.Run(() => HandleClientLoopAsync(session, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientLoopAsync(ClientSession session, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                PacketFrame? frame = await FrameCodec.ReadFrameAsync(session.Stream, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                switch (frame.MsgType)
                {
                    case MsgType.Command:
                        CommandRequest request = FrameCodec.DeserializeJson<CommandRequest>(frame);
                        CommandResponse response = await ProcessCommandAsync(request, cancellationToken).ConfigureAwait(false);
                        await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, response), cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case MsgType.FileChunk:
                        FileChunkPacket chunk = FileChunkPacket.FromPayload(frame.Payload);
                        // Offload bounded disk I/O and SHA-256 verification so the socket loop stays responsive.
                        _ = Task.Run(async () =>
                        {
                            CommandResponse ack;
                            await _chunkConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                ack = await _fileTransfers.HandleChunkAsync(chunk, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                ack = Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "Failed to process file chunk.");
                            }
                            finally
                            {
                                _chunkConcurrency.Release();
                            }

                            try
                            {
                                await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, ack), cancellationToken)
                                    .ConfigureAwait(false);

                                if (ack.Ok && ack.Data is not null)
                                {
                                    ChunkAckResult? chunkAck = ack.Data.Value.Deserialize<ChunkAckResult>(FrameCodec.JsonOptions);
                                    if (chunkAck is { Completed: true, File: not null } && !ack.IsDuplicate)
                                    {
                                        var evtData = JsonSerializer.SerializeToElement(chunkAck.File, FrameCodec.JsonOptions);
                                        await BroadcastEventAsync(
                                            new ServerEvent(ProtocolEvents.FileUploaded, DateTimeOffset.UtcNow, evtData),
                                            cancellationToken).ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (Exception)
                            {
                                RemoveAndDisposeClient(session.SessionId);
                            }
                        }, CancellationToken.None);
                        break;

                    default:
                        var badType = new CommandResponse(
                            string.Empty,
                            Ok: false,
                            ErrorCode: ProtocolErrorCodes.BadRequest,
                            ErrorMessage: $"Unexpected client frame type: {frame.MsgType}.");
                        await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, badType), cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception)
        {
            // Normal disconnect, reset, or malformed frame — clean up session safely.
        }
        finally
        {
            RemoveAndDisposeClient(session.SessionId);
        }
    }

    private async Task<CommandResponse> ProcessCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ClientRequestId))
        {
            return new CommandResponse(
                string.Empty,
                Ok: false,
                ErrorCode: ProtocolErrorCodes.MissingRequestId,
                ErrorMessage: "clientRequestId is required for all commands.");
        }

        if (string.IsNullOrWhiteSpace(request.Action))
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "action is required.");
        }

        try
        {
            switch (request.Action.ToUpperInvariant())
            {
                case ProtocolActions.Ping:
                    var pong = JsonSerializer.SerializeToElement(
                        new { serverTimeUtc = DateTimeOffset.UtcNow, connectedClients = ConnectedClientCount },
                        FrameCodec.JsonOptions);
                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: pong);

                case ProtocolActions.RegisterPatient:
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Missing registration payload.");
                    }

                    RegisterPatientPayload? regPayload = request.Data.Value.Deserialize<RegisterPatientPayload>(FrameCodec.JsonOptions);
                    if (regPayload is null || string.IsNullOrWhiteSpace(regPayload.PatientCode) || string.IsNullOrWhiteSpace(regPayload.FullName))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "patientCode and fullName are required.");
                    }

                    (RegisterPatientResult result, bool isDuplicate) = await _repository
                        .RegisterPatientIdempotentAsync(request.ClientRequestId, regPayload, cancellationToken)
                        .ConfigureAwait(false);

                    JsonElement resultJson = JsonSerializer.SerializeToElement(result, FrameCodec.JsonOptions);
                    if (!isDuplicate)
                    {
                        await BroadcastEventAsync(
                            new ServerEvent(ProtocolEvents.PatientRegistered, DateTimeOffset.UtcNow, resultJson),
                            cancellationToken).ConfigureAwait(false);
                    }

                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: resultJson, IsDuplicate: isDuplicate);

                case ProtocolActions.CallNext:
                    // Stub hook for F2 queue scheduler integration.
                    string room = request.Data?.Deserialize<CallNextPayload>(FrameCodec.JsonOptions)?.RoomName ?? "PHONG_1";
                    var callData = JsonSerializer.SerializeToElement(
                        new { roomName = room, calledAtUtc = DateTimeOffset.UtcNow, note = "F2 scheduler hook ready" },
                        FrameCodec.JsonOptions);
                    await BroadcastEventAsync(
                        new ServerEvent(ProtocolEvents.NextCalled, DateTimeOffset.UtcNow, callData),
                        cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: callData);

                case ProtocolActions.BroadcastMessage:
                    await BroadcastEventAsync(
                        new ServerEvent(ProtocolEvents.SystemNotice, DateTimeOffset.UtcNow, request.Data),
                        cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(request.ClientRequestId, Ok: true);

                case ProtocolActions.GetFileMetadata:
                    if (request.Data is null || !request.Data.Value.TryGetProperty("fileId", out JsonElement idEl))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "fileId is required.");
                    }

                    string? fileId = idEl.GetString();
                    if (string.IsNullOrWhiteSpace(fileId))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "fileId cannot be empty.");
                    }

                    FileUploadResult? meta = await _repository.GetFileMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
                    if (meta is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.NotFound, $"File metadata '{fileId}' not found.");
                    }

                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(meta, FrameCodec.JsonOptions));

                default:
                    return Error(request.ClientRequestId, ProtocolErrorCodes.UnknownAction, $"Unknown action: {request.Action}");
            }
        }
        catch (JsonException)
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Invalid JSON payload format.");
        }
        catch (Exception)
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.InternalError, "Internal server error.");
        }
    }

    private void RemoveAndDisposeClient(string sessionId)
    {
        if (_clients.TryRemove(sessionId, out ClientSession? session))
        {
            session.Dispose();
        }
    }

    private static CommandResponse Error(string requestId, string code, string message) =>
        new(requestId, Ok: false, ErrorCode: code, ErrorMessage: message);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        _listener = null;

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown cancellation.
            }
        }

        foreach (string id in _clients.Keys.ToList())
        {
            RemoveAndDisposeClient(id);
        }

        _cts.Dispose();
    }

    private sealed class ClientSession(string sessionId, TcpClient client) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private volatile bool _disposed;

        public string SessionId { get; } = sessionId;
        public NetworkStream Stream { get; } = client.GetStream();

        public Task SendFrameAsync(PacketFrame frame, CancellationToken cancellationToken) =>
            SendRawFrameAsync(FrameCodec.Encode(frame), cancellationToken);

        public async Task SendRawFrameAsync(byte[] encodedFrame, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ClientSession));
            }

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(ClientSession));
                }

                await Stream.WriteAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
                await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                Stream.Dispose();
            }
            catch
            {
                // Ignore stream disposal race.
            }

            try
            {
                client.Dispose();
            }
            catch
            {
                // Ignore socket disposal race.
            }
        }
    }
}
