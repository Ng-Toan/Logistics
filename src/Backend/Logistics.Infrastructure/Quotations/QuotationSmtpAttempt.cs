using Logistics.Application.Abstractions.Email;
using MailKit.Net.Smtp;

namespace Logistics.Infrastructure.Quotations;

public sealed record QuotationSmtpResult(string State, string? ErrorCode);

public static class QuotationSmtpAttempt
{
    public static async Task<QuotationSmtpResult> SendAsync(IEmailSender sender, QuotationEmailPayload payload, CancellationToken ct)
    {
        try
        {
            await sender.SendAsync(payload.Recipient, payload.Subject, payload.Html, ct);
            return new("SENT", null);
        }
        catch (SmtpCommandException e) when (e.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.MessageNotAccepted)
        { return new("FAILED", "SMTP_REJECTED"); }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            // Includes disconnect failure after acceptance, cancellation, timeout and arbitrary
            // provider errors. IEmailSender cannot prove that the remote server did not accept it.
            return new("UNKNOWN", "SMTP_OUTCOME_UNKNOWN");
        }
    }
}
