using System.Net;
using EntClinic.Server;
using EntClinic.Server.Database;

IPAddress bindAddress = IPAddress.Any;
int port = 5000;
string dbPath = Path.Combine(AppContext.BaseDirectory, "ent_clinic.db");
string storageDir = Path.Combine(AppContext.BaseDirectory, "storage");

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--ip" when i + 1 < args.Length:
            bindAddress = IPAddress.Parse(args[++i]);
            break;
        case "--port" when i + 1 < args.Length:
            port = int.Parse(args[++i]);
            break;
        case "--db" when i + 1 < args.Length:
            dbPath = args[++i];
            break;
        case "--storage" when i + 1 < args.Length:
            storageDir = args[++i];
            break;
    }
}

var options = new ServerOptions
{
    BindAddress = bindAddress,
    Port = port,
    DatabasePath = dbPath,
    StorageDirectory = storageDir
};

using var repository = new SqliteClinicRepository(options.DatabasePath);
await repository.InitializeAsync();

var recoveryService = new QueueRecoveryService(repository);
QueueRecoveryReport recoveryReport = await recoveryService.RecoverAsync();
Console.WriteLine(QueueRecoveryService.FormatConsoleSummary(recoveryReport));

await using var server = new EntTcpServer(options, repository);
await server.StartAsync();

Console.WriteLine($"[EntClinic.Server] Listening on {options.BindAddress}:{server.BoundPort}");
Console.WriteLine($"[EntClinic.Server] Database: {options.DatabasePath}");
Console.WriteLine($"[EntClinic.Server] Storage : {options.StorageDirectory}");
Console.WriteLine("[EntClinic.Server] Press Ctrl+C to stop.");

var shutdown = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.TrySetResult();
};

await shutdown.Task;
Console.WriteLine("[EntClinic.Server] Shutting down...");
