namespace Logistics.Contracts.Contracts;

// Populated from verified business sources and explicit legal content supplied by
// Admin; never synthesize a historical snapshot from today's data.
public sealed record ContractSnapshotData(
 long RequestId, long QuotationId, int QuotationVersion, int ContractVersion,
 SnapshotParty Customer, SnapshotParty Issuer,
 IReadOnlyList<SnapshotStop> Stops, IReadOnlyList<SnapshotCargo> CargoLots,
 IReadOnlyList<SnapshotCharge> Charges, SnapshotAmounts Amounts,
 string? ApprovedLegalTerms, string? LegalTermsVersion, ContractDepositTerms? DepositTerms = null)
{
 public Logistics.Contracts.Quotations.QuotationRouteBasis? PricingBasis { get; init; }
 public byte[]? CompanyLogoBytes { get; init; }
 public string? CompanyLogoContentType { get; init; }
 public string? CompanyEmail { get; init; }
}
public sealed record ContractDepositTerms(int DeadlineHours, string StartsFrom, bool StopsEffectAfterUnpaidExpiry);
public sealed record SnapshotParty(long? CustomerId, string Name, string Address, string? TaxCode, string? Email, string? Phone, string? CustomerType = null);
public sealed record SnapshotStop(long Id, string Type, int Sequence, string Address, decimal? Latitude, decimal? Longitude);
public sealed record SnapshotCargo(long Id, string Name, long PickupStopId, long DeliveryStopId, decimal Quantity, string Unit);
public sealed record SnapshotCharge(string Description, decimal Quantity, decimal UnitPrice, decimal Amount);
public sealed record SnapshotAmounts(decimal TotalAmount, decimal DepositPercentage, decimal DepositAmount, decimal RemainingAmount);
