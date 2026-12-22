using EntClinic.Protocol;

namespace EntClinic.Server;

/// <summary>
/// Persistence boundary shared between F1 (TCP server core) and F3 (database schema &amp; crash recovery).
/// </summary>
public interface IClinicRepository
{
    /// <summary>Initializes database schema and ensures WAL durability settings.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically registers a patient with idempotency protection keyed by <paramref name="clientRequestId"/>.
    /// Repeated calls with the same key return the exact original registration result without allocating a new queue number.
    /// </summary>
    Task<(RegisterPatientResult Result, bool IsDuplicate)> RegisterPatientIdempotentAsync(
        string clientRequestId,
        RegisterPatientPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Looks up a previously cached response payload for any idempotent command key.</summary>
    Task<string?> GetIdempotencyResponseJsonAsync(string clientRequestId, CancellationToken cancellationToken = default);

    /// <summary>Persists metadata of a verified uploaded medical file.</summary>
    Task SaveFileMetadataAsync(FileUploadResult metadata, CancellationToken cancellationToken = default);

    /// <summary>Retrieves persisted metadata for a previously uploaded file by its identifier.</summary>
    Task<FileUploadResult?> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default);

    /// <summary>Retrieves persisted metadata for a previously uploaded file by its idempotency requestId.</summary>
    Task<FileUploadResult?> GetFileMetadataByRequestIdAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>Returns the total number of persisted registrations (useful for D5/D7 verification).</summary>
    Task<int> CountRegistrationsAsync(CancellationToken cancellationToken = default);
}
