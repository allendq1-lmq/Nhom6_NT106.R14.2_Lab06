using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using EntClinic.Client;
using EntClinic.Protocol;
using EntClinic.Server;

namespace EntClinic.Tests;

public sealed class ClientReliabilityTests : IAsyncLifetime
{
    private string _tempDir = string.Empty;

    public Task InitializeAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ent_client_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NetClient_AutoReconnects_AfterServerRestart()
    {
        string dbPath = Path.Combine(_tempDir, "d4_reconnect.db");
        string storageDir = Path.Combine(_tempDir, "storage_d4");

        (SqliteClinicRepository repo1, EntTcpServer server1) = await StartServerAsync(0, dbPath, storageDir);
        int port = server1.BoundPort;

        await using var client = new NetClient("D4-CLIENT") { ReconnectDelayMs = 120 };
        var reconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Reconnected += () => reconnectedTcs.TrySetResult();

        await client.ConnectAsync("127.0.0.1", port);
        CommandResponse pingBefore = await client.SendCommandAsync(ProtocolActions.Ping);
        Assert.True(pingBefore.Ok);

        // Simulate hard server crash, then restart on the same port and DB.
        await server1.DisposeAsync();
        repo1.Dispose();

        (SqliteClinicRepository repo2, EntTcpServer server2) = await StartServerAsync(port, dbPath, storageDir);
        try
        {
            await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            CommandResponse pingAfter = await client.SendCommandAsync(ProtocolActions.Ping);
            Assert.True(pingAfter.Ok);
        }
        finally
        {
            await server2.DisposeAsync();
            repo2.Dispose();
        }
    }

    [Fact]
    public async Task NetClient_IdempotentRegister_ThreeClicksWhileDisconnected_ReturnsSameQueueNumber()
    {
        int port = GetFreeTcpPort();
        string dbPath = Path.Combine(_tempDir, "d5_part1.db");
        string storageDir = Path.Combine(_tempDir, "storage_d5_1");

        await using var client = new NetClient("RECEPTION-D5-1") { ReconnectDelayMs = 120 };
        await client.ConnectWithAutoReconnectAsync("127.0.0.1", port);

        string sharedReqId = Guid.NewGuid().ToString("N");
        var payload = new RegisterPatientPayload("BN-D5-01", "Nguyen Van D5", true);

        // Simulate 3 clicks while disconnected before server comes online.
        Task<CommandResponse> c1 = client.SendIdempotentCommandAsync(ProtocolActions.RegisterPatient, payload, sharedReqId);
        Task<CommandResponse> c2 = client.SendIdempotentCommandAsync(ProtocolActions.RegisterPatient, payload, sharedReqId);
        Task<CommandResponse> c3 = client.SendIdempotentCommandAsync(ProtocolActions.RegisterPatient, payload, sharedReqId);

        await Task.Delay(150);
        Assert.False(c1.IsCompleted);

        (SqliteClinicRepository repo, EntTcpServer server) = await StartServerAsync(port, dbPath, storageDir);
        try
        {
            CommandResponse[] responses = await Task.WhenAll(c1, c2, c3).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.All(responses, r => Assert.True(r.Ok, r.ErrorMessage));

            int[] queueNumbers = responses
                .Select(r => r.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!.QueueNumber)
                .Distinct()
                .ToArray();

            Assert.Single(queueNumbers);
            Assert.Equal(1, await repo.CountRegistrationsAsync());
        }
        finally
        {
            await server.DisposeAsync();
            repo.Dispose();
        }
    }

    [Fact]
    public async Task NetClient_TwoDesksRegister10Each_WithServerCrashMidway_PersistsExactly20Unique()
    {
        string dbPath = Path.Combine(_tempDir, "d5_part2.db");
        string storageDir = Path.Combine(_tempDir, "storage_d5_2");

        (SqliteClinicRepository repo1, EntTcpServer server1) = await StartServerAsync(0, dbPath, storageDir);
        int port = server1.BoundPort;

        await using var desk1 = new NetClient("DESK-1") { ReconnectDelayMs = 120 };
        await using var desk2 = new NetClient("DESK-2") { ReconnectDelayMs = 120 };
        await desk1.ConnectAsync("127.0.0.1", port);
        await desk2.ConnectAsync("127.0.0.1", port);

        var tasks = new List<Task<CommandResponse>>(20);
        for (int i = 1; i <= 10; i++)
        {
            tasks.Add(desk1.SendIdempotentCommandAsync(
                ProtocolActions.RegisterPatient,
                new RegisterPatientPayload($"D1-{i:D2}", $"Patient D1 {i}", i % 2 == 0),
                Guid.NewGuid().ToString("N")));

            tasks.Add(desk2.SendIdempotentCommandAsync(
                ProtocolActions.RegisterPatient,
                new RegisterPatientPayload($"D2-{i:D2}", $"Patient D2 {i}", i % 2 != 0),
                Guid.NewGuid().ToString("N")));
        }

        // Wait until at least 2 records hit SQLite, then kill server mid-batch.
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && await repo1.CountRegistrationsAsync() < 2)
        {
            await Task.Delay(2);
        }

        await server1.DisposeAsync();
        repo1.Dispose();

        await Task.Delay(150);

        (SqliteClinicRepository repo2, EntTcpServer server2) = await StartServerAsync(port, dbPath, storageDir);
        try
        {
            CommandResponse[] all = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(all, r => Assert.True(r.Ok, r.ErrorMessage));

            int[] uniqueQueues = all
                .Select(r => r.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!.QueueNumber)
                .Distinct()
                .ToArray();

            Assert.Equal(20, uniqueQueues.Length);
            Assert.Equal(20, await repo2.CountRegistrationsAsync());
        }
        finally
        {
            await server2.DisposeAsync();
            repo2.Dispose();
        }
    }

    [Fact]
    public async Task NetClient_DownloadHeavyFile2Point5Mb_VerifySha256AndDoesNotBlockPing()
    {
        byte[] originalBytes = new byte[(int)(2.5 * 1024 * 1024)];
        RandomNumberGenerator.Fill(originalBytes);
        string expectedSha = Sha256Helper.ComputeHex(originalBytes);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync(serverCts.Token);
            using NetworkStream stream = accepted.GetStream();
            int totalChunks = (int)Math.Ceiling((double)originalBytes.Length / FileChunkPacket.DefaultChunkSize);

            while (!serverCts.Token.IsCancellationRequested)
            {
                PacketFrame? frame = await FrameCodec.ReadFrameAsync(stream, serverCts.Token);
                if (frame is null)
                {
                    break;
                }

                CommandRequest req = FrameCodec.DeserializeJson<CommandRequest>(frame);
                CommandResponse res;
                if (req.Action == ClinicActions.DownloadFileChunk)
                {
                    DownloadFileChunkPayload p = req.Data!.Value.Deserialize<DownloadFileChunkPayload>(FrameCodec.JsonOptions)!;
                    int offset = p.ChunkIndex * FileChunkPacket.DefaultChunkSize;
                    int count = Math.Min(FileChunkPacket.DefaultChunkSize, originalBytes.Length - offset);
                    string b64 = Convert.ToBase64String(originalBytes, offset, count);

                    var chunk = new DownloadFileChunkResult(
                        p.FileId,
                        "endoscopy_d6.bin",
                        p.ChunkIndex,
                        totalChunks,
                        originalBytes.LongLength,
                        expectedSha,
                        b64);

                    res = new CommandResponse(req.ClientRequestId, Ok: true, Data: JsonSerializer.SerializeToElement(chunk, FrameCodec.JsonOptions));
                }
                else
                {
                    res = new CommandResponse(req.ClientRequestId, Ok: true, Data: JsonSerializer.SerializeToElement(new { pong = true }, FrameCodec.JsonOptions));
                }

                await FrameCodec.WriteFrameAsync(stream, FrameCodec.CreateJsonFrame(MsgType.Response, res), serverCts.Token);
            }
        });

        try
        {
            await using var client = new NetClient("ROOM1-D6");
            await client.ConnectAsync("127.0.0.1", port);

            double lastProgress = 0;
            var progress = new Progress<double>(p => lastProgress = p);

            Task<DownloadedFile> downloadTask = client.DownloadFileAsync("FILE-D6", progress);
            Task pingTask = Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    CommandResponse ping = await client.SendCommandAsync(ProtocolActions.Ping);
                    Assert.True(ping.Ok);
                }
            });

            await Task.WhenAll(downloadTask, pingTask).WaitAsync(TimeSpan.FromSeconds(10));
            DownloadedFile downloaded = await downloadTask;

            Assert.Equal(expectedSha, downloaded.Sha256);
            Assert.Equal(originalBytes, downloaded.Bytes);
            Assert.True(lastProgress >= 99.9);
        }
        finally
        {
            await serverCts.CancelAsync();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static async Task<(SqliteClinicRepository Repo, EntTcpServer Server)> StartServerAsync(
        int port,
        string dbPath,
        string storageDir)
    {
        var repo = new SqliteClinicRepository(dbPath);
        await repo.InitializeAsync();
        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = port,
            DatabasePath = dbPath,
            StorageDirectory = storageDir
        };
        var server = new EntTcpServer(options, repo);
        await server.StartAsync();
        return (repo, server);
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
