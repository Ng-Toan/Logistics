using System.Net;
using System.Text;
using Logistics.Application.Contracts;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Logistics.Infrastructure.Contracts;

namespace Logistics.Api.Controllers;

[AllowAnonymous]
[Route("deposit")]
public sealed class DepositController(IDepositPaymentService payments, IAntiforgery antiforgery,
    IOptions<VnPayOptions> vnPay) : ControllerBase
{
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
    private void PrivatePage()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        var providerOrigin = vnPay.Value.IsReady
            ? " " + new Uri(vnPay.Value.PaymentUrl).GetLeftPart(UriPartial.Authority) : "";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'"
            + providerOrigin + "; frame-ancestors 'none'; base-uri 'none'";
    }
    private ContentResult Page(string body, int code = 200)
    {
        PrivatePage();
        return new ContentResult
        {
            StatusCode = code, ContentType = "text/html; charset=utf-8",
            Content = "<!doctype html><html lang=\"vi\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Thanh toán cọc - Logistics</title><style>body{margin:0;background:#f6f2fc;color:#211333;font:16px system-ui}main{max-width:34rem;margin:5vh auto;padding:1.5rem}article{background:white;border:1px solid #e3d9ef;border-radius:1rem;padding:clamp(1.4rem,5vw,2.5rem);box-shadow:0 12px 35px #24154216}h1{font-size:clamp(1.6rem,5vw,2.1rem)}.label{color:#67567b}strong{font-size:1.2rem}button{width:100%;min-height:3.25rem;border:0;border-radius:.6rem;background:#5830a3;color:white;font:600 1rem system-ui;cursor:pointer}button:hover{background:#43227f}button:focus-visible{outline:3px solid #a55efa;outline-offset:3px}.notice{padding:1rem;border-radius:.6rem;background:#f6f2fc}p{line-height:1.55}</style></head><body><main><article>" + body + "</article></main></body></html>"
        };
    }
    private ContentResult Render(PublicDepositPage data, string? token, bool returned = false)
    {
        var title = data.State switch
        {
            "PAID" => "Đã thanh toán cọc", "EXPIRED" => "Đã quá hạn thanh toán",
            "PROCESSING" => "Đang xử lý giao dịch", "VERIFYING" => "Đang xác minh giao dịch",
            "WAITING_EMAIL" => "Đang chuẩn bị thông tin",
            "UNAVAILABLE" => "Thanh toán chưa khả dụng",
            "AWAITING_PAYMENT" => "Chờ thanh toán cọc",
            _ => "Trạng thái thanh toán cọc"
        };
        var html = new StringBuilder("<p class=\"label\">LOGISTICS · HỢP ĐỒNG</p><h1>").Append(E(title))
            .Append("</h1><p>Mã hợp đồng: <strong>").Append(E(data.ContractNumber))
            .Append("</strong></p><p>Tiền cọc: <strong>").Append(E(data.Amount.ToString("N0", new System.Globalization.CultureInfo("vi-VN"))))
            .Append(" đ</strong></p>");
        if (data.DueAt is { } due) html.Append("<p>Hạn thanh toán: ").Append(E(due.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm 'GMT+7'"))).Append("</p>");
        if (data.State != "PAID" && (returned || data.RequiresVerification))
            html.Append("<p class=\"notice\">Kết quả đang được đối chiếu với VNPay. Hãy tải lại trang sau ít phút; không thanh toán lại khi giao dịch còn đang xác minh.</p>");
        if (data.State == "UNAVAILABLE") html.Append("<p class=\"notice\">Hệ thống chưa thể mở thanh toán. Vui lòng liên hệ bộ phận hỗ trợ.</p>");
        if (data.CanPay && !returned && token is not null)
        {
            var csrf = antiforgery.GetAndStoreTokens(HttpContext);
            html.Append("<form method=\"post\" action=\"").Append(E(Request.PathBase + "/deposit/start"))
                .Append("\"><input type=\"hidden\" name=\"token\" value=\"").Append(E(token))
                .Append("\"><input type=\"hidden\" name=\"").Append(E(csrf.FormFieldName))
                .Append("\" value=\"").Append(E(csrf.RequestToken)).Append("\"><button type=\"submit\">Thanh toán qua VNPay</button></form>");
        }
        return Page(html.ToString());
    }
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return Page("<h1>Liên kết không hợp lệ</h1>", 404);
        var data = await payments.ReadPublicAsync(token, ct);
        return data is null ? Page("<h1>Liên kết không hợp lệ</h1>", 404) : Render(data, token);
    }
    [HttpPost("start")]
    public async Task<IActionResult> Start([FromForm] string? token, CancellationToken ct)
    {
        try { await antiforgery.ValidateRequestAsync(HttpContext); }
        catch (AntiforgeryValidationException) { return Page("<h1>Phiên không hợp lệ</h1><p>Hãy mở lại liên kết trong email.</p>", 400); }
        if (string.IsNullOrEmpty(token)) return Page("<h1>Liên kết không hợp lệ</h1>", 404);
        try
        {
            var url = await payments.BeginAsync(token, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "", ct);
            PrivatePage();
            return Redirect(url.Url);
        }
        catch (ContractUnavailableException e) { return Page("<h1>Chưa thể thanh toán</h1><p>" + E(e.Message) + "</p>", 409); }
    }
    [HttpGet("return")]
    public async Task<IActionResult> Return(CancellationToken ct)
    {
        if(Request.Query["vnp_TxnRef"].ToString().StartsWith("F34",StringComparison.Ordinal))
        {
            var fields=Request.Query.ToDictionary(x=>x.Key,x=>x.Value.ToString());
            var gateway=HttpContext.RequestServices.GetRequiredService<FinalPaymentGateway>();
            var status=await gateway.ReadReturnStatus(fields,ct);
            return status switch
            {
                Logistics.Domain.Enums.PaymentStatus.Success => Page("<h1>Đã thanh toán phần còn lại</h1>"),
                Logistics.Domain.Enums.PaymentStatus.Failed => Page("<h1>Giao dịch không thành công</h1><p>Mở lại liên kết thanh toán hoặc liên hệ bộ phận hỗ trợ.</p>"),
                null => Page("<h1>Không xác minh được phản hồi</h1>",400),
                _ => Page("<h1>Đang đối soát khoản thanh toán</h1><p>Mở lại liên kết trong email để xem kết quả.</p>")
            };
        }
        PublicDepositPage? data;
        try { data = await payments.ReadReturnAsync(Request.Query.ToDictionary(x => x.Key, x => x.Value.ToString()), ct); }
        catch (ContractUnavailableException) { return Page("<h1>Chưa xác minh được kết quả</h1><p>Hãy thử lại sau.</p>", 503); }
        return data is null ? Page("<h1>Không xác minh được kết quả</h1>", 400) : Render(data, null, true);
    }
}
