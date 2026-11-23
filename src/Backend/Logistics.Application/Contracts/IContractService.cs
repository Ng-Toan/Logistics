using Logistics.Contracts.Contracts;

namespace Logistics.Application.Contracts;

public interface IContractService
{
    Task<ContractPage> ListAsync(string? search, int page, CancellationToken ct, string? status = null);
    Task<ContractDetail> ReadAsync(long id, CancellationToken ct);
    Task<ContractDetail> CreateAsync(CreateContractInput input, long actor, CancellationToken ct);
    Task<ContractDetail> UpdateAsync(long id, UpdateContractInput input, long actor, CancellationToken ct);
    Task<ContractDetail> ReviseAsync(long id, ContractVersionInput input, long actor, CancellationToken ct);
    Task<ContractDetail> RejectAsync(long id, ContractRejectionInput input, long actor, CancellationToken ct);
    Task<ContractDetail> ExportAsync(long id, ContractVersionInput input, long actor, string key, CancellationToken ct);
    Task<ContractDetail> AddEvidenceAsync(long id, ContractVersionInput input, ContractEvidenceFile file, long actor, string key, CancellationToken ct);
    Task<ContractDetail> DeleteEvidenceAsync(long id, long fileId, ContractVersionInput input, long actor, CancellationToken ct);
    Task<ContractDetail> ReorderAsync(long id, ContractFileOrderInput input, long actor, CancellationToken ct);
    Task<ContractDetail> SignAsync(long id, ContractSigningInput input, long actor, CancellationToken ct);
    Task<ContractDetail> ResendAsync(long id, ContractResendInput input, long actor, CancellationToken ct);
    Task<ContractDownload> DownloadAsync(long id, long fileId, CancellationToken ct);
}
public interface IContractFileStore
{
    Task<string> PutAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct);
    Task<byte[]> ReadAsync(string storageKey, long expectedLength, string expectedHash, CancellationToken ct);
}
public interface IContractPdfRenderer
{
    Task<byte[]> RenderAsync(string number, ContractSnapshotData snapshot, ContractTermsInput terms, CancellationToken ct);
}
// Proposed integration boundary, not an assertion of Khiem's approved API.
// GetOrCreate MUST be idempotent by ContractId; never start/rotate a payment transaction here.
public interface IContractDepositGateway
{
    Task<ContractDepositLink> GetOrCreateAsync(long contractId, CancellationToken ct);
    Task<ContractDepositState> ReadAsync(long contractId, CancellationToken ct);
}
public sealed record ContractDepositLink(long ContractId, string Url);
public sealed record ContractDepositState(long ContractId, string State, DateTimeOffset? DueAt,
    DateTimeOffset? PaidAt = null, bool RequiresVerification = false);
public sealed class ContractUnavailableException(string message) : Exception(message);
public sealed class ContractDepositGatewayException(string message,bool transient) : Exception(message)
{
    public bool Transient {get;}=transient;
}
public sealed class ContractFileTooLargeException(string message) : Exception(message);
