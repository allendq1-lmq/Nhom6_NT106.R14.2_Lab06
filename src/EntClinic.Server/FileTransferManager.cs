using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EntClinic.Protocol;

namespace EntClinic.Server;

/// <summary>
/// Manages asynchronous chunked file uploads on disk with SHA-256 integrity verification
/// and safe path sanitization (preventing path traversal and unbounded disk writes).
/// </summary>
public sealed class FileTransferManager
{
    private readonly string _storageRoot;
    private readonly string _tempRoot;
    private readonly long _maxUploadFileSize;
    private readonly IClinicRepository _repository;
    private readonly ConcurrentDictionary<string, UploadSession> _sessions = new();

    public FileTransferManager(string storageRoot, long maxUploadFileSize, IClinicRepository repository)
    {
        _storageRoot = Path.GetFullPath(storageRoot);
        _tempRoot = Path.Combine(_storageRoot, ".tmp");
        _maxUploadFileSize = maxUploadFileSize;
        _repository = repository;

        Directory.CreateDirectory(_storageRoot);
        Directory.CreateDirectory(_tempRoot);
    }

    /// <summary>Receives one chunk and returns a duplicate-safe acknowledgement for the upload session.</summary>
    public async Task<CommandResponse> HandleChunkAsync(FileChunkPacket chunk, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chunk.RequestId))
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.MissingRequestId, "FileChunk requestId is required.");
        }

        if (string.IsNullOrWhiteSpace(chunk.VisitId))
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "FileChunk visitId is required.");
        }

        if (chunk.TotalSize <= 0 || chunk.TotalSize > _maxUploadFileSize)
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, $"File size must be between 1 and {_maxUploadFileSize} bytes.");
        }

        int expectedTotalChunks = (int)((chunk.TotalSize + FileChunkPacket.DefaultChunkSize - 1) / FileChunkPacket.DefaultChunkSize);
        if (chunk.TotalChunks != expectedTotalChunks || chunk.ChunkIndex < 0 || chunk.ChunkIndex >= chunk.TotalChunks)
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError,
                $"Invalid chunkIndex/totalChunks. Expected totalChunks={expectedTotalChunks} for totalSize={chunk.TotalSize}.");
        }

        bool isFinalChunk = chunk.ChunkIndex == chunk.TotalChunks - 1;
        long expectedChunkBytes = isFinalChunk
            ? chunk.TotalSize - (long)chunk.ChunkIndex * FileChunkPacket.DefaultChunkSize
            : FileChunkPacket.DefaultChunkSize;
        if (chunk.Data.Length != expectedChunkBytes)
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError,
                $"Invalid chunk byte length. Expected {expectedChunkBytes} bytes for chunk {chunk.ChunkIndex}.");
        }

        if (string.IsNullOrWhiteSpace(chunk.Sha256) || chunk.Sha256.Length != 64 || !chunk.Sha256.All(char.IsAsciiHexDigit))
        {
            return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "Expected a 64-character hex SHA-256 digest.");
        }

        FileUploadResult? existing = await _repository.GetFileMetadataByRequestIdAsync(chunk.RequestId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var dupAck = new ChunkAckResult(chunk.RequestId, chunk.ChunkIndex, chunk.TotalChunks, Completed: true, File: existing);
            return Ok(chunk.RequestId, dupAck, isDuplicate: true);
        }

        string safeCategory = SanitizeSegment(string.IsNullOrWhiteSpace(chunk.FileCategory) ? "general" : chunk.FileCategory);
        string safeFileName = SanitizeFileName(chunk.FileName);
        // Hash RequestId to prevent collisions across distinct raw IDs and avoid Windows reserved device names.
        string tempKey = Sha256Helper.ComputeHex(Encoding.UTF8.GetBytes(chunk.RequestId));
        string tempFilePath = Path.Combine(_tempRoot, $"{tempKey}.part");
        EnsurePathInsideRoot(tempFilePath, _tempRoot);

        UploadSession session = _sessions.GetOrAdd(chunk.RequestId, _ => new UploadSession(
            TempFilePath: tempFilePath,
            SafeCategory: safeCategory,
            SafeFileName: safeFileName,
            VisitId: chunk.VisitId,
            TotalChunks: chunk.TotalChunks,
            TotalSize: chunk.TotalSize,
            ExpectedSha256: chunk.Sha256.ToLowerInvariant()));

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.CompletedResult is not null)
            {
                var dupAck = new ChunkAckResult(chunk.RequestId, chunk.ChunkIndex, chunk.TotalChunks, true, session.CompletedResult);
                return Ok(chunk.RequestId, dupAck, isDuplicate: true);
            }

            if (chunk.TotalChunks != session.TotalChunks || chunk.TotalSize != session.TotalSize ||
                !string.Equals(chunk.Sha256, session.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "Chunk metadata does not match existing upload session.");
            }

            if (!session.ReceivedChunks.Contains(chunk.ChunkIndex))
            {
                await using (var fs = new FileStream(
                    session.TempFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    useAsync: true))
                {
                    long writeOffset = (long)chunk.ChunkIndex * FileChunkPacket.DefaultChunkSize;
                    if (writeOffset + chunk.Data.Length > session.TotalSize)
                    {
                        return Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "Chunk payload exceeds declared total file size.");
                    }

                    fs.Position = writeOffset;
                    await fs.WriteAsync(chunk.Data, cancellationToken).ConfigureAwait(false);
                }

                session.ReceivedChunks.Add(chunk.ChunkIndex);
            }

            if (session.ReceivedChunks.Count < session.TotalChunks)
            {
                var partialAck = new ChunkAckResult(chunk.RequestId, chunk.ChunkIndex, chunk.TotalChunks, Completed: false);
                return Ok(chunk.RequestId, partialAck);
            }

            // All chunks received — verify SHA-256 asynchronously on disk.
            string actualSha = await Sha256Helper.ComputeFileHexAsync(session.TempFilePath, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualSha),
                Encoding.ASCII.GetBytes(session.ExpectedSha256)))
            {
                CleanupTempFile(session.TempFilePath);
                _sessions.TryRemove(chunk.RequestId, out _);
                return Error(chunk.RequestId, ProtocolErrorCodes.ChecksumMismatch,
                    $"SHA-256 mismatch. Expected {session.ExpectedSha256}, computed {actualSha}.");
            }

            string fileId = Guid.NewGuid().ToString("N");
            string categoryDir = Path.Combine(_storageRoot, session.SafeCategory);
            Directory.CreateDirectory(categoryDir);

            string storedName = $"{fileId}_{session.SafeFileName}";
            string finalPath = Path.Combine(categoryDir, storedName);
            EnsurePathInsideRoot(finalPath, _storageRoot);

            File.Move(session.TempFilePath, finalPath, overwrite: true);

            string relativePath = Path.Combine(session.SafeCategory, storedName).Replace('\\', '/');
            var result = new FileUploadResult(
                FileId: fileId,
                RequestId: chunk.RequestId,
                VisitId: session.VisitId,
                FileName: session.SafeFileName,
                FileCategory: session.SafeCategory,
                RelativePath: relativePath,
                FileSize: session.TotalSize,
                Sha256: actualSha,
                UploadedAtUtc: DateTimeOffset.UtcNow);

            try
            {
                await _repository.SaveFileMetadataAsync(result, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                CleanupTempFile(finalPath);
                _sessions.TryRemove(chunk.RequestId, out _);
                throw;
            }

            session.CompletedResult = result;
            _sessions.TryRemove(chunk.RequestId, out _);

            var doneAck = new ChunkAckResult(chunk.RequestId, chunk.ChunkIndex, chunk.TotalChunks, Completed: true, File: result);
            return Ok(chunk.RequestId, doneAck);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private static string SanitizeSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (char ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
            }
            else if (Array.IndexOf(invalid, ch) >= 0 || ch is '.' or '/' or '\\')
            {
                sb.Append('_');
            }
        }

        string cleaned = sb.ToString();
        if (string.IsNullOrEmpty(cleaned) || IsWindowsReservedName(cleaned))
        {
            return "item";
        }

        return cleaned;
    }

    private static bool IsWindowsReservedName(string name)
    {
        string upper = name.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    private static string SanitizeFileName(string fileName)
    {
        string baseName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "upload.bin" : fileName);
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(baseName.Length);
        foreach (char ch in baseName)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' ? '_' : ch);
        }

        string cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) || cleaned is "." or ".." ? "upload.bin" : cleaned;
    }

    private static void EnsurePathInsideRoot(string candidatePath, string rootPath)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        string fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(fullRoot, comparison))
        {
            throw new InvalidOperationException("Resolved upload path escapes storage root.");
        }
    }

    private static void CleanupTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure for transient temp file.
        }
    }

    private static CommandResponse Ok<T>(string requestId, T data, bool isDuplicate = false)
    {
        JsonElement json = JsonSerializer.SerializeToElement(data, FrameCodec.JsonOptions);
        return new CommandResponse(requestId, Ok: true, Data: json, IsDuplicate: isDuplicate);
    }

    private static CommandResponse Error(string requestId, string code, string message) =>
        new(requestId, Ok: false, ErrorCode: code, ErrorMessage: message);

    private sealed class UploadSession(
        string TempFilePath,
        string SafeCategory,
        string SafeFileName,
        string VisitId,
        int TotalChunks,
        long TotalSize,
        string ExpectedSha256)
    {
        public string TempFilePath { get; } = TempFilePath;
        public string SafeCategory { get; } = SafeCategory;
        public string SafeFileName { get; } = SafeFileName;
        public string VisitId { get; } = VisitId;
        public int TotalChunks { get; } = TotalChunks;
        public long TotalSize { get; } = TotalSize;
        public string ExpectedSha256 { get; } = ExpectedSha256;
        public HashSet<int> ReceivedChunks { get; } = [];
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public FileUploadResult? CompletedResult { get; set; }
    }
}
