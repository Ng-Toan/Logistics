using Logistics.Contracts.Quotations;

namespace Logistics.Application.Contracts;

// Backend configuration only; snapshot these values when a create command
// creates a contract. Never recalculate a historical contract from current options.
public sealed class ContractBusinessOptions
{
    public const string Section = "ContractBusiness";
    public decimal DepositPercentage { get; set; } = 30m;
    public int DepositDeadlineHours { get; set; } = 48;
    public int MaxEvidenceFiles { get; set; } = 10;
    public long MaxEvidenceFileBytes { get; set; } = 5_000_000;
    public long MaxEvidenceTotalBytes { get; set; } = 10_000_000;
    public bool IsValid => DepositPercentage is > 0 and < 100
        && decimal.Round(DepositPercentage, 2) == DepositPercentage
        && DepositDeadlineHours == 48 && MaxEvidenceFiles is > 0 and <= 10
        && MaxEvidenceFileBytes is > 0 and <= 5_000_000
        && MaxEvidenceTotalBytes >= MaxEvidenceFileBytes && MaxEvidenceTotalBytes <= 10_000_000;
}

public sealed record ContractDepositSnapshot(decimal Total, decimal Percentage, decimal Deposit, decimal Remaining);

public static class ContractBusinessPolicy
{
    public static ContractDepositSnapshot CalculateDeposit(decimal total, decimal snapshottedPercentage)
    {
        if (!QuotationMoney.IsWholeVnd(total) || total <= 0
            || snapshottedPercentage is <= 0 or >= 100 || decimal.Round(snapshottedPercentage, 2) != snapshottedPercentage)
            throw new ArgumentOutOfRangeException(nameof(total), "Tổng nguyên VND và tỷ lệ cọc phải hợp lệ.");
        var deposit = decimal.Round(checked(total * snapshottedPercentage / 100m), 0, MidpointRounding.AwayFromZero);
        return new(total, snapshottedPercentage, deposit, total - deposit);
    }

    public static ContractDepositSnapshot AtCreation(decimal total, ContractBusinessOptions options)
    {
        if (!options.IsValid) throw new InvalidOperationException("ContractBusiness chưa cấu hình hợp lệ.");
        return CalculateDeposit(total, options.DepositPercentage);
    }

    // Pure recovery calculation, not permission to write sent_at or a payment deadline.
    // Persist these fields atomically only after the first SMTP success has been recorded.
    public static DateTimeOffset? DepositDueAt(DateTimeOffset? firstSuccessfulEmailAt, DateTimeOffset? persistedDueAt)
        => persistedDueAt ?? firstSuccessfulEmailAt?.AddHours(48);
}
