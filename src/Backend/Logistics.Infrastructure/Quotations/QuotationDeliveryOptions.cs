namespace Logistics.Infrastructure.Quotations;

// No configuration file is modified. Missing explicit readiness stops publication/delivery.
public sealed class QuotationDeliveryOptions
{
    public const string Section = "QuotationDelivery";
    public bool Enabled { get; set; }
    public string PublicBaseUrl { get; set; } = "";
    public string KeyRingPath { get; set; } = "";
    public string ApplicationName { get; set; } = "Logistics.QuotationDelivery";
    public int LeaseSeconds { get; set; } = 120;
    public int SmtpTimeoutSeconds { get; set; } = 60;
    public int PollSeconds { get; set; } = 5;
    // Optional process-scoped restriction for a supervised real-mail check.
    // Both fields are required together; normal delivery leaves both empty.
    public string OnlyQuotationNumber { get; set; } = "";
    public string OnlyRecipient { get; set; } = "";
    public bool HasValidRestriction => string.IsNullOrWhiteSpace(OnlyQuotationNumber) && string.IsNullOrWhiteSpace(OnlyRecipient)
        || System.Text.RegularExpressions.Regex.IsMatch(OnlyQuotationNumber ?? "", @"\AQUO-[0-9]{6,}\z")
        && System.Net.Mail.MailAddress.TryCreate(OnlyRecipient, out var address) && address.Address == OnlyRecipient;

    public bool IsValid => Enabled && HasValidRestriction && Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && !string.IsNullOrWhiteSpace(KeyRingPath) && !string.IsNullOrWhiteSpace(ApplicationName)
        && SmtpTimeoutSeconds is > 0 and <= 4_294_967 && LeaseSeconds >= (long)SmtpTimeoutSeconds + 30
        && PollSeconds is > 0 and <= 4_294_967;
}

public sealed record QuotationEmailPayload(string Recipient, string Subject, string Html, string Token);
