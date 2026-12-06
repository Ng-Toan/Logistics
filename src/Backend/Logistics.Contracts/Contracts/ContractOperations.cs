namespace Logistics.Contracts.Contracts;

public sealed record ContractTermsInput
{
    public string CustomerAddress { get; init; } = "";
    public string CustomerRepresentative { get; init; } = "";
    public string CustomerTitle { get; init; } = "";
    public string IssuerName { get; init; } = "";
    public string IssuerAddress { get; init; } = "";
    public string IssuerTaxCode { get; init; } = "";
    public string IssuerRepresentative { get; init; } = "";
    public string IssuerTitle { get; init; } = "";
    public string IssuerPhone { get; init; } = "";
    public string LegalTerms { get; init; } = "";
    public string LegalTermsVersion { get; init; } = "";
    public string Notes { get; init; } = "";
}
public sealed record CreateContractInput(long QuotationId, ContractTermsInput Terms);
public sealed record UpdateContractInput(long RowVersion, ContractTermsInput Terms);
public sealed record ContractVersionInput(long RowVersion);
public sealed record ContractResendInput(long RowVersion, bool ConfirmPossibleDuplicate = false);
public sealed record ContractRejectionInput(long RowVersion, string Reason);
public sealed record ContractSigningInput(long RowVersion, DateTimeOffset CompletedSigningAt, bool PagesAndSignaturesConfirmed);
public sealed record ContractFileOrderInput(long RowVersion, IReadOnlyList<long> FileIds);
public sealed record ContractFileInfo(long Id, string Name, string ContentType, long ByteLength, int? Position, string Sha256, string Purpose);
public sealed record ContractSummary(long Id, string Number, long RequestId, string RequestCode, long QuotationId,
    string QuotationNumber, string CustomerName, int Version, string Status, decimal Total, decimal Deposit,
    decimal Remaining, long RowVersion, bool IsCurrent, DateTimeOffset? CompletedSigningAt, DateTimeOffset? SentAt, DateTimeOffset? DepositDueAt)
{
    public Logistics.Contracts.Staff.InternalReviewInfo? InternalReview { get; init; }
    public Logistics.Contracts.TransportRequests.RequestFulfillment? Fulfillment { get; init; }
    public decimal ValidPaidAmount { get; init; }
    // A historical contract may show the same root progress, but cannot open collection.
    public bool CanAssessFinalCollection => IsCurrent && Status=="ACTIVE"
        && Fulfillment is {CanAssessFinalCollection:true} progress && progress.CurrentContractId==Id;
}
public sealed record ContractDetail(ContractSummary Contract, ContractSnapshotData? Snapshot, ContractTermsInput? Terms,
    IReadOnlyList<ContractFileInfo> Files, string Resolution, ContractEmailStatus? Delivery);
public sealed record ContractPage(IReadOnlyList<ContractSummary> Items, int TotalCount, int Page, int PageSize);
public sealed record ContractEmailStatus(string State, int AttemptCount, string? ErrorCode, DateTimeOffset? FirstSentAt, bool DuplicateWarning);
public sealed record ContractDownload(byte[] Bytes, string ContentType, string Name);
public sealed record ContractEvidenceLimits(int MaxFiles, long MaxFileBytes, long MaxTotalBytes);
