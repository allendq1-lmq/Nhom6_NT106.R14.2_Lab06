using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server;

namespace EntClinic.Tests;

public sealed class TcpServerIntegrationTests : IAsyncLifetime
{
    private string _tempDir = string.Empty;
    private SqliteClinicRepository _repository = null!;
    private EntTcpServer _server = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ent_server_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        string dbPath = Path.Combine(_tempDir, "clinic_test.db");
        string storageDir = Path.Combine(_tempDir, "storage");

        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = 0,
            DatabasePath = dbPath,
            StorageDirectory = storageDir
        };

        _repository = new SqliteClinicRepository(options.DatabasePath);
        await _repository.InitializeAsync();

        _server = new EntTcpServer(options, _repository);
        await _server.StartAsync();
        _port = _server.BoundPort;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _repository.Dispose();

        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup for Windows SQLite file handles.
            }
        }
    }

    [Fact]
    public async Task FiveConcurrentClients_AllReceiveBroadcastEvent()
    {
        const int clientCount = 5;
        var clients = new List<TestClient>();
        try
        {
            for (int i = 0; i < clientCount; i++)
            {
                clients.Add(await TestClient.ConnectAsync(_port));
            }

            // Wait until server tracks all 5 connected sessions
            await WaitUntilAsync(() => _server.ConnectedClientCount == clientCount, TimeSpan.FromSeconds(5));

            var payload = JsonSerializer.SerializeToElement(new { message = "Hello LAN", room = "P1" }, FrameCodec.JsonOptions);
            await _server.BroadcastEventAsync(new ServerEvent(ProtocolEvents.SystemNotice, DateTimeOffset.UtcNow, payload));

            foreach (TestClient client in clients)
            {
                ServerEvent? evt = await client.WaitForEventAsync(ProtocolEvents.SystemNotice, TimeSpan.FromSeconds(5));
                Assert.NotNull(evt);
                Assert.Equal("Hello LAN", evt.Data!.Value.GetProperty("message").GetString());
            }
        }
        finally
        {
            foreach (TestClient c in clients)
            {
                c.Dispose();
            }
        }
    }

    [Fact]
    public async Task Broadcast_WhenOneClientDropsAbruptly_OtherClientsStillReceive()
    {
        using TestClient dropped = await TestClient.ConnectAsync(_port);
        using TestClient alive = await TestClient.ConnectAsync(_port);
        await WaitUntilAsync(() => _server.ConnectedClientCount == 2, TimeSpan.FromSeconds(5));

        dropped.Abort();

        var data = JsonSerializer.SerializeToElement(new { message = "still-alive" }, FrameCodec.JsonOptions);
        await _server.BroadcastEventAsync(new ServerEvent(ProtocolEvents.SystemNotice, DateTimeOffset.UtcNow, data));

        ServerEvent? evt = await alive.WaitForEventAsync(ProtocolEvents.SystemNotice, TimeSpan.FromSeconds(5));
        Assert.NotNull(evt);
        Assert.Equal("still-alive", evt.Data!.Value.GetProperty("message").GetString());
        await WaitUntilAsync(() => _server.ConnectedClientCount == 1, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RegisterPatient_SameClientRequestIdThreeTimes_ReturnsSameQueueNumber()
    {
        using TestClient client = await TestClient.ConnectAsync(_port);
        string requestId = Guid.NewGuid().ToString("N");
        var regData = JsonSerializer.SerializeToElement(
            new RegisterPatientPayload("BN-001", "Nguyen Van A", true),
            FrameCodec.JsonOptions);

        CommandResponse r1 = await client.SendCommandAsync(new CommandRequest(requestId, ProtocolActions.RegisterPatient, "RECEPTION-1", regData));
        CommandResponse r2 = await client.SendCommandAsync(new CommandRequest(requestId, ProtocolActions.RegisterPatient, "RECEPTION-1", regData));
        CommandResponse r3 = await client.SendCommandAsync(new CommandRequest(requestId, ProtocolActions.RegisterPatient, "RECEPTION-1", regData));

        Assert.True(r1.Ok);
        Assert.True(r2.Ok);
        Assert.True(r3.Ok);
        Assert.False(r1.IsDuplicate);
        Assert.True(r2.IsDuplicate);
        Assert.True(r3.IsDuplicate);

        RegisterPatientResult p1 = r1.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!;
        RegisterPatientResult p2 = r2.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!;
        RegisterPatientResult p3 = r3.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!;

        Assert.Equal(p1.QueueNumber, p2.QueueNumber);
        Assert.Equal(p1.QueueNumber, p3.QueueNumber);
        Assert.Equal(p1.VisitId, p2.VisitId);
        Assert.Equal(1, await _repository.CountRegistrationsAsync());
    }

    [Fact]
    public async Task RegisterPatient_TwoClientsSend10ConcurrentlyEach_Creates20DistinctQueueNumbers()
    {
        using TestClient deskA = await TestClient.ConnectAsync(_port);
        using TestClient deskB = await TestClient.ConnectAsync(_port);

        static async Task<List<RegisterPatientResult>> RegisterBatchAsync(TestClient client, string prefix)
        {
            var results = new List<RegisterPatientResult>(10);
            for (int i = 0; i < 10; i++)
            {
                var data = JsonSerializer.SerializeToElement(
                    new RegisterPatientPayload($"{prefix}-{i:D2}", $"Patient {prefix} {i}", i % 2 == 0),
                    FrameCodec.JsonOptions);
                var req = new CommandRequest(Guid.NewGuid().ToString("N"), ProtocolActions.RegisterPatient, prefix, data);
                CommandResponse res = await client.SendCommandAsync(req);
                Assert.True(res.Ok, res.ErrorMessage);
                results.Add(res.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!);
            }

            return results;
        }

        Task<List<RegisterPatientResult>> taskA = RegisterBatchAsync(deskA, "DESK-A");
        Task<List<RegisterPatientResult>> taskB = RegisterBatchAsync(deskB, "DESK-B");
        List<RegisterPatientResult>[] batches = await Task.WhenAll(taskA, taskB);

        var all = batches.SelectMany(b => b).ToList();
        Assert.Equal(20, all.Count);
        Assert.Equal(20, all.Select(x => x.QueueNumber).Distinct().Count());
        Assert.Equal(20, await _repository.CountRegistrationsAsync());
    }

    [Fact]
    public async Task FileTransfer_Over2MbIn64KbChunks_ConcurrentCallNextNotBlockedAndSha256Matches()
    {
        using TestClient uploader = await TestClient.ConnectAsync(_port);
        using TestClient room1 = await TestClient.ConnectAsync(_port);

        // 2.5 MB random binary simulating heavy endoscopy image
        byte[] fileBytes = new byte[(int)(2.5 * 1024 * 1024)];
        RandomNumberGenerator.Fill(fileBytes);
        string expectedSha = Sha256Helper.ComputeHex(fileBytes);
        string transferId = Guid.NewGuid().ToString("N");
        int totalChunks = (int)Math.Ceiling((double)fileBytes.Length / FileChunkPacket.DefaultChunkSize);

        Task<FileUploadResult> uploadTask = Task.Run(async () =>
        {
            FileUploadResult? completed = null;
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * FileChunkPacket.DefaultChunkSize;
                int count = Math.Min(FileChunkPacket.DefaultChunkSize, fileBytes.Length - offset);
                byte[] slice = new byte[count];
                Buffer.BlockCopy(fileBytes, offset, slice, 0, count);

                var chunk = new FileChunkPacket(
                    transferId,
                    "visit-d6",
                    "endoscopy_heavy.bin",
                    "endoscopy",
                    i,
                    totalChunks,
                    fileBytes.Length,
                    expectedSha,
                    slice);

                CommandResponse ack = await uploader.SendFileChunkAsync(chunk);
                Assert.True(ack.Ok, ack.ErrorMessage);
                ChunkAckResult chunkAck = ack.Data!.Value.Deserialize<ChunkAckResult>(FrameCodec.JsonOptions)!;
                if (chunkAck.Completed)
                {
                    completed = chunkAck.File;
                }
            }

            Assert.NotNull(completed);
            return completed;
        });

        // Simultaneously issue CALL_NEXT commands from Room 1
        var callData = JsonSerializer.SerializeToElement(new CallNextPayload("PHONG_1"), FrameCodec.JsonOptions);
        for (int i = 0; i < 10; i++)
        {
            CommandResponse callRes = await room1.SendCommandAsync(
                new CommandRequest(Guid.NewGuid().ToString("N"), ProtocolActions.CallNext, "ROOM-1", callData));
            Assert.True(callRes.Ok);
        }

        FileUploadResult uploaded = await uploadTask;
        Assert.Equal(expectedSha, uploaded.Sha256);
        Assert.Equal(fileBytes.LongLength, uploaded.FileSize);

        string fullPath = Path.Combine(_tempDir, "storage", uploaded.RelativePath);
        Assert.True(File.Exists(fullPath));
        string actualDiskSha = await Sha256Helper.ComputeFileHexAsync(fullPath);
        Assert.Equal(expectedSha, actualDiskSha);

        ServerEvent? evt = await room1.WaitForEventAsync(ProtocolEvents.FileUploaded, TimeSpan.FromSeconds(5));
        Assert.NotNull(evt);
        Assert.Equal(expectedSha, evt.Data!.Value.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task FileTransfer_ChecksumMismatch_ReturnsErrorAndDoesNotCommitFinalFile()
    {
        using TestClient uploader = await TestClient.ConnectAsync(_port);
        byte[] content = new byte[128 * 1024];
        RandomNumberGenerator.Fill(content);
        string wrongSha = new('0', 64);
        string transferId = Guid.NewGuid().ToString("N");
        int totalChunks = 2;

        CommandResponse? lastAck = null;
        for (int i = 0; i < totalChunks; i++)
        {
            byte[] slice = content[(i * 65536)..((i + 1) * 65536)];
            var chunk = new FileChunkPacket(
                transferId,
                "visit-bad",
                "corrupt.bin",
                "endoscopy",
                i,
                totalChunks,
                content.Length,
                wrongSha,
                slice);
            lastAck = await uploader.SendFileChunkAsync(chunk);
        }

        Assert.NotNull(lastAck);
        Assert.False(lastAck.Ok);
        Assert.Equal(ProtocolErrorCodes.ChecksumMismatch, lastAck.ErrorCode);

        string tempDir = Path.Combine(_tempDir, "storage", ".tmp");
        string categoryDir = Path.Combine(_tempDir, "storage", "endoscopy");
        Assert.Empty(Directory.Exists(tempDir) ? Directory.GetFiles(tempDir) : []);
        Assert.Empty(Directory.Exists(categoryDir) ? Directory.GetFiles(categoryDir) : []);
        Assert.Null(await _repository.GetFileMetadataByRequestIdAsync(transferId));
    }

    [Fact]
    public async Task RegisterPatient_ConcurrentRetriesSameRequestId_CreatesSingleRecord()
    {
        using TestClient c1 = await TestClient.ConnectAsync(_port);
        using TestClient c2 = await TestClient.ConnectAsync(_port);
        using TestClient c3 = await TestClient.ConnectAsync(_port);
        string sharedRequestId = Guid.NewGuid().ToString("N");
        var data = JsonSerializer.SerializeToElement(
            new RegisterPatientPayload("BN-CONC", "Tran Thi B", false),
            FrameCodec.JsonOptions);

        CommandResponse[] responses = await Task.WhenAll(
            c1.SendCommandAsync(new CommandRequest(sharedRequestId, ProtocolActions.RegisterPatient, "DESK-1", data)),
            c2.SendCommandAsync(new CommandRequest(sharedRequestId, ProtocolActions.RegisterPatient, "DESK-2", data)),
            c3.SendCommandAsync(new CommandRequest(sharedRequestId, ProtocolActions.RegisterPatient, "DESK-3", data)));

        Assert.All(responses, r => Assert.True(r.Ok, r.ErrorMessage));
        Assert.Single(responses, r => !r.IsDuplicate);
        Assert.Equal(2, responses.Count(r => r.IsDuplicate));

        int[] queueNumbers = responses
            .Select(r => r.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!.QueueNumber)
            .Distinct()
            .ToArray();
        Assert.Single(queueNumbers);
        Assert.Equal(1, await _repository.CountRegistrationsAsync());
    }

    [Fact]
    public async Task FileTransfer_PathTraversalAttempt_IsSanitizedInsideStorageRoot()
    {
        using TestClient uploader = await TestClient.ConnectAsync(_port);
        byte[] content = new byte[1024];
        RandomNumberGenerator.Fill(content);
        string sha = Sha256Helper.ComputeHex(content);

        var chunk = new FileChunkPacket(
            RequestId: Guid.NewGuid().ToString("N"),
            VisitId: "visit-sec",
            FileName: "..\\..\\evil.bin",
            FileCategory: "../../escape",
            ChunkIndex: 0,
            TotalChunks: 1,
            TotalSize: content.Length,
            Sha256: sha,
            Data: content);

        CommandResponse ack = await uploader.SendFileChunkAsync(chunk);
        Assert.True(ack.Ok, ack.ErrorMessage);

        ChunkAckResult chunkAck = ack.Data!.Value.Deserialize<ChunkAckResult>(FrameCodec.JsonOptions)!;
        Assert.True(chunkAck.Completed);
        string storageRoot = Path.GetFullPath(Path.Combine(_tempDir, "storage")) + Path.DirectorySeparatorChar;
        string finalFullPath = Path.GetFullPath(Path.Combine(_tempDir, "storage", chunkAck.File!.RelativePath));
        Assert.StartsWith(storageRoot, finalFullPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(finalFullPath));
    }

    [Fact]
    public async Task Command_MissingAction_ReturnsBadRequest()
    {
        using TestClient client = await TestClient.ConnectAsync(_port);
        CommandResponse res = await client.SendCommandAsync(new CommandRequest(Guid.NewGuid().ToString("N"), "", "CLIENT-1"));

        Assert.False(res.Ok);
        Assert.Equal(ProtocolErrorCodes.BadRequest, res.ErrorCode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout period.");
            }
            await Task.Delay(25);
        }
    }

    private sealed class TestClient : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _readLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly Queue<ServerEvent> _bufferedEvents = new();

        private TestClient(TcpClient tcp)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
        }

        public static async Task<TestClient> ConnectAsync(int port)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            return new TestClient(tcp);
        }

        public async Task<CommandResponse> SendCommandAsync(CommandRequest request)
        {
            PacketFrame frame = FrameCodec.CreateJsonFrame(MsgType.Command, request);
            await WriteAsync(frame);
            return await ReadResponseAsync(request.ClientRequestId);
        }

        public async Task<CommandResponse> SendFileChunkAsync(FileChunkPacket chunk)
        {
            var frame = new PacketFrame(MsgType.FileChunk, chunk.ToPayload());
            await WriteAsync(frame);
            return await ReadResponseAsync(chunk.RequestId);
        }

        public async Task<ServerEvent?> WaitForEventAsync(string eventType, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (_bufferedEvents)
                {
                    if (_bufferedEvents.Count > 0)
                    {
                        ServerEvent next = _bufferedEvents.Dequeue();
                        if (next.EventType == eventType)
                        {
                            return next;
                        }
                    }
                }

                using var cts = new CancellationTokenSource(deadline - DateTime.UtcNow);
                await _readLock.WaitAsync(cts.Token);
                try
                {
                    PacketFrame? frame = await FrameCodec.ReadFrameAsync(_stream, cts.Token);
                    if (frame is null)
                    {
                        return null;
                    }

                    if (frame.MsgType == MsgType.Event)
                    {
                        ServerEvent evt = FrameCodec.DeserializeJson<ServerEvent>(frame);
                        if (evt.EventType == eventType)
                        {
                            return evt;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                finally
                {
                    _readLock.Release();
                }
            }

            return null;
        }

        private async Task WriteAsync(PacketFrame frame)
        {
            await _writeLock.WaitAsync();
            try
            {
                await FrameCodec.WriteFrameAsync(_stream, frame);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task<CommandResponse> ReadResponseAsync(string expectedRequestId)
        {
            await _readLock.WaitAsync();
            try
            {
                while (true)
                {
                    PacketFrame? frame = await FrameCodec.ReadFrameAsync(_stream);
                    if (frame is null)
                    {
                        throw new EndOfStreamException("Server closed connection.");
                    }

                    if (frame.MsgType == MsgType.Event)
                    {
                        ServerEvent evt = FrameCodec.DeserializeJson<ServerEvent>(frame);
                        lock (_bufferedEvents)
                        {
                            _bufferedEvents.Enqueue(evt);
                        }
                        continue;
                    }

                    if (frame.MsgType == MsgType.Response)
                    {
                        CommandResponse res = FrameCodec.DeserializeJson<CommandResponse>(frame);
                        if (res.ClientRequestId == expectedRequestId)
                        {
                            return res;
                        }
                    }
                }
            }
            finally
            {
                _readLock.Release();
            }
        }

        public void Abort()
        {
            _tcp.Client.LingerState = new LingerOption(true, 0);
            _tcp.Close();
        }

        public void Dispose()
        {
            _stream.Dispose();
            _tcp.Dispose();
            _readLock.Dispose();
            _writeLock.Dispose();
        }
    }
}
