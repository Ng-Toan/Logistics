using Logistics.Domain.Entities;

namespace Logistics.Infrastructure.Quotations;

public static class QuotationClaimRules
{
    public static bool Owns(QuotationEmailOutbox current, Guid? worker, long generation, DateTimeOffset now)
        => worker.HasValue && current.State == "PROCESSING" && current.ClaimedBy == worker
            && current.ClaimGeneration == generation && current.LeaseUntil > now;
}
