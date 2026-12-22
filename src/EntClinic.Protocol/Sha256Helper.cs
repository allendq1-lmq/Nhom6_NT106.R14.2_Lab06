using System.Security.Cryptography;

namespace EntClinic.Protocol;

/// <summary>
/// Utility helpers for computing lowercase hexadecimal SHA-256 checksums.
/// </summary>
public static class Sha256Helper
{
    /// <summary>Computes the lowercase hex SHA-256 digest of an in-memory buffer.</summary>
    public static string ComputeHex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>Computes the lowercase hex SHA-256 digest of a file on disk asynchronously.</summary>
    public static async Task<string> ComputeFileHexAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
