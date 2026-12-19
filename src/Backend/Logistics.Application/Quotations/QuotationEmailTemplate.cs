using System.Net;
using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public sealed record QuotationEmailContent(string Subject, string HtmlBody);

// Pure rendering: no token generation/expiry policy, no transport and no state mutation.
public static class QuotationEmailTemplate
{
    public static QuotationEmailContent Render(QuotationDetailResponse snapshot, Uri reviewLink)
    {
        if (!reviewLink.IsAbsoluteUri || reviewLink.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(reviewLink.UserInfo) || !string.IsNullOrEmpty(reviewLink.Fragment))
            throw new ArgumentException("Link phản hồi phải là URL HTTP/HTTPS tuyệt đối, không chứa tài khoản hoặc fragment.", nameof(reviewLink));
        var quote = snapshot.Quotation;
        var data = new QuotationPublicPage(quote.QuotationNumber, quote.VersionNumber, quote.ValidUntil,
            quote.TotalAmount, snapshot.Items.OrderBy(i => i.SequenceNumber)
                .Select(i => new QuotationPublicLine(i.Description, i.Quantity, i.UnitPrice, i.Amount)).ToArray(), false, "")
            { CustomerName = quote.CustomerName, RequestCode = quote.RequestCode, Branding = snapshot.Branding };
        var body = QuotationSheetTemplate.Body(data, notificationOnly: true)
            + "<div class=\"review-action\"><p><a class=\"review-button\" style=\"display:inline-block;background:#2563eb;color:white;padding:12px 20px;text-decoration:none;border-radius:6px\" href=\""
            + WebUtility.HtmlEncode(reviewLink.AbsoluteUri)
            + "\">Xem báo giá và phản hồi</a></p><p>Mở liên kết chỉ để xem thông tin. Bạn cần xác nhận trên trang phản hồi để gửi quyết định.</p></div><p>Trân trọng kính chào!</p>";
        return new("Báo giá vận chuyển " + quote.QuotationNumber.Replace("\r", "").Replace("\n", ""),
            QuotationSheetTemplate.Document(body, "Bảng báo giá " + quote.QuotationNumber));
    }
}
