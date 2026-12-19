using System.Globalization;
using System.Net;
using System.Text;

namespace Logistics.Application.Quotations;

// Shared document presentation for mail and the read-only public page. No writes/transport.
public static class QuotationSheetTemplate
{
    private static readonly Lazy<string> Logo = new(() =>
    {
        using var stream = typeof(QuotationSheetTemplate).Assembly.GetManifestResourceStream("Logistics.Quotations.Utc2Logo")
            ?? throw new InvalidOperationException("Missing bundled UTC2 quotation logo.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray());
    });
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
    private static string Money(decimal value) => value.ToString("#,##0.##", CultureInfo.InvariantCulture);

    public static string Body(QuotationPublicPage data, bool notificationOnly = false)
    {
        var company = data.Branding ?? Logistics.Contracts.Settings.DocumentBranding.From(new());
        var logo = company.LogoBytes is {Length:>0} bytes && company.LogoContentType is "image/png" or "image/jpeg"
            ? "data:"+company.LogoContentType+";base64,"+Convert.ToBase64String(bytes) : Logo.Value;
        var body = new StringBuilder("<header style=\"display:flex;align-items:center;gap:20px;border-bottom:2px solid #2563eb;padding-bottom:20px;margin-bottom:24px\">")
            .Append("<img alt=\"Logo công ty\" width=\"84\" height=\"84\" style=\"display:block;object-fit:contain;flex:0 0 84px\" src=\"").Append(logo).Append("\">")
            .Append("<div style=\"flex:1;text-align:center\"><p style=\"margin:0;font-size:22px;font-weight:700;letter-spacing:.4px\">").Append(E(company.CompanyName))
            .Append("</p><p style=\"margin:6px 0 0;color:#536780\">Địa chỉ: ").Append(E(company.CompanyAddress)).Append("</p><p>").Append(E(company.CompanyEmail)).Append("</p></div></header>")
            .Append("<h1 style=\"text-align:center;margin:20px 0 24px;font-size:28px;letter-spacing:1px\">").Append(notificationOnly ? "THÔNG BÁO BÁO GIÁ VẬN CHUYỂN" : "BẢNG BÁO GIÁ").Append("</h1>");
        body.Append("<p><strong>Số báo giá:</strong> ").Append(E(data.Number)).Append(" · Phiên bản: ").Append(data.Version).Append("</p>");
        if (!string.IsNullOrWhiteSpace(data.CustomerName))
            body.Append("<p><strong>Kính gửi:</strong> ").Append(E(data.CustomerName)).Append("</p>");
        if (notificationOnly)
        {
            body.Append("<p>Chúng tôi đã gửi báo giá dịch vụ vận chuyển đến quý khách. Vui lòng bấm <strong>Xem báo giá và phản hồi</strong> bên dưới để xem các khoản phí và gửi quyết định.</p><p><strong>Hạn phản hồi (giờ Việt Nam):</strong> ")
                .Append(data.ValidUntil.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)).Append("</p>");
            return body.ToString();
        }
        if (data.Route is { } route)
        {
            body.Append("<section><h2>Tuyến tính cước</h2><p>")
                .Append(E(route.VehicleName)).Append(" · ")
                .Append(E(route.DistanceKm.ToString("0.###", CultureInfo.GetCultureInfo("vi-VN"))))
                .Append(" km dự kiến</p><ol>");
            foreach (var stop in route.Stops)
                body.Append("<li>").Append(stop.Type == "Pickup" ? "Lấy hàng · " : "Giao hàng · ")
                    .Append(E(stop.Address)).Append("</li>");
            body.Append("</ol><p style=\"white-space:pre-line\">").Append(E(route.HandlingSummary)).Append("</p></section>");
        }
        body.Append("<p>Trân trọng gửi quý khách bảng báo giá dịch vụ vận chuyển như sau:</p>")
            .Append("<div style=\"overflow-x:auto\"><table cellpadding=\"10\" cellspacing=\"0\" style=\"width:100%;border-collapse:collapse;table-layout:fixed\"><thead><tr style=\"background:#eff6ff\">");
        string[] labels = ["STT", "Nội dung khoản phí", "Số lượng", "Đơn giá (VND)", "Thành tiền (VND)"];
        int[] widths = [7, 37, 12, 22, 22];
        for (var i = 0; i < labels.Length; i++)
            body.Append("<th scope=\"col\" style=\"border:1px solid #9ba9bb;width:").Append(widths[i]).Append("%;padding:10px 6px;text-align:")
                .Append(i == 0 ? "center" : i == 1 ? "left" : "right").Append("\">").Append(labels[i]).Append("</th>");
        body.Append("</tr></thead><tbody>");
        var position = 0;
        foreach (var line in data.Lines)
        {
            body.Append("<tr><td style=\"border:1px solid #9ba9bb;text-align:center;vertical-align:middle;padding:10px 6px\">").Append(++position)
                .Append("</td><td style=\"border:1px solid #9ba9bb;text-align:left;vertical-align:middle;padding:10px 8px;overflow-wrap:anywhere;word-break:break-word;white-space:pre-wrap\">").Append(E(line.Description));
            foreach (var value in new[] { line.Quantity.ToString("0.###", CultureInfo.InvariantCulture), Money(line.UnitPrice), Money(line.Amount) })
                body.Append("</td><td style=\"border:1px solid #9ba9bb;text-align:right;vertical-align:middle;padding:10px 6px;overflow-wrap:anywhere\">").Append(value);
            body.Append("</td></tr>");
        }
        body.Append("</tbody><tfoot><tr style=\"background:#eff6ff\"><th scope=\"row\" colspan=\"4\" style=\"border:1px solid #9ba9bb;text-align:right;padding:12px 8px\">TỔNG CỘNG (VND)</th>")
            .Append("<td style=\"border:1px solid #9ba9bb;text-align:right;padding:12px 6px;font-weight:700;overflow-wrap:anywhere\">").Append(Money(data.Total))
            .Append("</td></tr></tfoot></table></div><p style=\"padding:14px 16px;background:#eff6ff;border-radius:8px;color:#1d4ed8;font-size:18px\"><strong>Tổng tiền khách thanh toán (VND): ").Append(Money(data.Total))
            .Append("</strong></p><p style=\"color:#536780\"><strong>Hạn hiệu lực (giờ Việt Nam):</strong> ")
            .Append(data.ValidUntil.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture))
            .Append("</p><p><strong>Ghi chú:</strong> ").Append(E(company.QuotationNote)).Append("</p>");
        return body.ToString();
    }

    public static string Document(string body, string title) => """
        <!doctype html><html lang="vi"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <style>body{margin:0;background:#f5f7fb;color:#172b46;font:14px/1.6 'Segoe UI',Arial,sans-serif;padding:24px 12px}main{max-width:800px;margin:auto;background:white;padding:24px;border:1px solid #d8e1ed;overflow-wrap:anywhere}textarea{display:block;box-sizing:border-box;width:100%;margin:12px 0;padding:10px;font:inherit}button,.review-button{display:inline-block;background:#2563eb;color:white;border:0;border-radius:6px;padding:12px 16px;margin:6px 4px 6px 0;font:inherit;text-decoration:none;cursor:pointer}@media(max-width:520px){main{padding:12px}h1{font-size:24px!important}}@media print{body{padding:0;background:white}main{border:0;max-width:none}.review-action{display:none}thead{display:table-header-group}tr{break-inside:avoid}}</style>
        """ + "<title>" + E(title) + "</title></head><body style=\"margin:0;background:#f5f7fb;color:#172b46;font:14px/1.6 'Segoe UI',Arial,sans-serif;padding:24px 12px\"><main style=\"max-width:800px;margin:auto;background:white;padding:28px;border:1px solid #d8e1ed;border-radius:12px;box-shadow:0 8px 28px rgba(23,43,70,.06);overflow-wrap:anywhere\">" + body + "</main></body></html>";
}
