using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.Quotations;

public enum QuotationReplyPermission { Record, Replay, Conflict, Unavailable }

public static class QuotationReplyRules
{
    // Call only after cryptographically authenticating the token. Database adapter must
    // load these rows under the Request -> Quotation -> Token lock order in one transaction.
    public static QuotationReplyPermission Evaluate(Quotation quote, EmailActionToken token,
        QuotationResponse? previous, CustomerResponseType decision, bool newerPublished,
        bool anotherAccepted, DateTimeOffset now)
    {
        if (!Enum.IsDefined(decision) || token.Scope != EmailActionScope.Quotation
            || token.RelatedEntityId != quote.Id)
            return QuotationReplyPermission.Unavailable;
        if (previous is not null)
        {
            if (previous.QuotationId != quote.Id) return QuotationReplyPermission.Unavailable;
            return previous.ResponseType == decision ? QuotationReplyPermission.Replay : QuotationReplyPermission.Conflict;
        }
        if (quote.Status != QuotationStatus.Sent || newerPublished || anotherAccepted
            || now >= quote.ValidUntil || now >= token.ExpiresAt
            || token.UsedAt.HasValue || token.SelectedAction.HasValue)
            return QuotationReplyPermission.Unavailable;
        return QuotationReplyPermission.Record;
    }
}
