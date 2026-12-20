using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

// Anonymous capability-token boundary. No authenticated account or client-supplied email.
public interface IQuotationPublicReplyService
{
    // Must remain read-only, including token UsedAt and delivery state.
    Task<QuotationPublicPage?> ReadAsync(string token, CancellationToken cancellationToken);
    // Adapter must atomically persist response/status/token and enforce durable replay.
    Task<QuotationPublicReplyResult> ReplyAsync(string token, QuotationReplyRequest input, CancellationToken cancellationToken);
}

public sealed record QuotationPublicLine(string Description, decimal Quantity, decimal UnitPrice, decimal Amount);
public sealed record QuotationPublicPage(string Number, int Version, DateTimeOffset ValidUntil,
    decimal Total, IReadOnlyList<QuotationPublicLine> Lines, bool CanReply, string Notice)
{
    public string? CustomerName { get; init; }
    public Logistics.Contracts.Settings.DocumentBranding? Branding { get; init; }
    public string? RequestCode { get; init; }
    public QuotationRouteBasis? Route { get; init; }
}
public enum QuotationPublicReplyResult { Recorded, Replayed, Conflict, Unavailable }
