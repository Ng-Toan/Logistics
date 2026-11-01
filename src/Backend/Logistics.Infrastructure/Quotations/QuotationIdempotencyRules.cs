namespace Logistics.Infrastructure.Quotations;

public enum QuotationReplayDecision { Replay, Conflict, Expired, Processing }

public static class QuotationIdempotencyRules
{
    public static QuotationReplayDecision Evaluate(string savedHash, string incomingHash, bool completed,
        DateTimeOffset replayUntil, bool hasResponse, DateTimeOffset now)
    {
        if (savedHash != incomingHash) return QuotationReplayDecision.Conflict;
        if (!completed) return QuotationReplayDecision.Processing;
        if (replayUntil <= now || !hasResponse) return QuotationReplayDecision.Expired;
        return QuotationReplayDecision.Replay;
    }
}
