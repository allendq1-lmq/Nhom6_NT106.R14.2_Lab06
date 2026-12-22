using System.Net;

namespace EntClinic.Server;

/// <summary>
/// Runtime configuration options for <see cref="EntTcpServer"/>.
/// </summary>
public sealed class ServerOptions
{
    /// <summary>IP address to bind the TCP listener to (default: all LAN interfaces).</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>TCP listening port. Set to 0 to let the OS assign an ephemeral port.</summary>
    public int Port { get; init; } = 5000;

    /// <summary>Path to the SQLite database file.</summary>
    public string DatabasePath { get; init; } = Path.Combine(AppContext.BaseDirectory, "ent_clinic.db");

    /// <summary>Directory on disk where uploaded medical files and temporary chunks are stored.</summary>
    public string StorageDirectory { get; init; } = Path.Combine(AppContext.BaseDirectory, "storage");

    /// <summary>Maximum allowed total size for a single uploaded file (default: 50 MB).</summary>
    public long MaxUploadFileSize { get; init; } = 50L * 1024 * 1024;
}
