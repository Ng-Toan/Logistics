using System.Globalization;
using System.Net;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Controllers;

[AllowAnonymous, Route("final-payment")]
public sealed class PublicFinalPaymentController(
    FinalPaymentGateway gateway,
    LogisticsDbContext db,
    IRequestFulfillmentService progress,
    IAntiforgery csrf,
    IOptions<VnPayOptions> vnPay,
    TimeProvider clock) : ControllerBase
{
    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? "");

    private void SetPrivateHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        var provider = vnPay.Value.IsReady ? " " + new Uri(vnPay.Value.PaymentUrl).GetLeftPart(UriPartial.Authority) : "";
        Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'" + provider + "; frame-ancestors 'none'; base-uri 'none'";
    }

    private ContentResult Page(string body, int status = 200)
    {
        SetPrivateHeaders();
        return new ContentResult
        {
            StatusCode = status,
            ContentType = "text/html; charset=utf-8",
            Content = """
                <!doctype html>
                <html lang="vi">
                <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Thanh toán phần còn lại · Logistics</title>
                <style>
                * { box-sizing: border-box; }
                body { margin: 0; padding: clamp(1rem, 5vw, 3rem); background: #f6f4fa; color: #211735; font: 1rem/1.5 system-ui, sans-serif; }
                main { max-width: 36rem; margin: 4vh auto; background: white; padding: clamp(1.25rem, 6vw, 2.5rem); border: 1px solid #e5ddec; border-radius: 1rem; overflow-wrap: anywhere; }
                h1 { margin: 0 0 1rem; font-size: clamp(1.5rem, 6vw, 2rem); line-height: 1.2; }
                button { width: 100%; min-height: 3rem; padding: .75rem; background: #543096; color: white; border: 0; border-radius: .5rem; font: inherit; font-weight: 600; cursor: pointer; }
                button:focus-visible { outline: 3px solid #6c42b9; outline-offset: 3px; }
                </style></head><body><main>
                """ + body + "</main></body></html>"
        };
    }

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        var grant = gateway.Parse(token);
        if (grant is null)
            return Page("<h1>Liên kết không hợp lệ</h1>", 404);

        Logistics.Contracts.TransportRequests.RequestFulfillment evidence;
        try { evidence = await progress.ReadAsync(grant.Root, ct); }
        catch (NotFoundException) { return Page("<h1>Liên kết không còn hiệu lực</h1>", 404); }

        decimal remaining;
        object? pendingRow;
        PaymentStatus? pendingStatus = null;
        DateTimeOffset? pendingExpiresAt = null;
        string body;

        if (grant.Contract is { } contractId && !grant.FrameworkAgreementId.HasValue)
        {
            if (evidence.CurrentContractId != contractId || evidence.RootRequestId != grant.Root)
                return Page("<h1>Liên kết không còn hiệu lực</h1>", 404);

            var contract = await db.Contracts.AsNoTracking().SingleAsync(c => c.Id == contractId, ct);
            remaining = contract.TotalAmount - (await gateway.Paid(contract.Id, ct) ?? 0);
            var pending = await db.PaymentTransactions.AsNoTracking()
                .Where(p => p.ContractId == contract.Id && p.Purpose == PaymentPurpose.FinalPayment &&
                    (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Expired))
                .Select(p => new { p.Status, p.GatewayExpiresAt }).FirstOrDefaultAsync(ct);
            pendingRow = pending;
            pendingStatus = pending?.Status;
            pendingExpiresAt = pending?.GatewayExpiresAt;
            body = "<h1>Thanh toán phần còn lại</h1><p>Hợp đồng <strong>" + Encode(contract.ContractNumber) + "</strong></p>";
        }
        else if (grant.FrameworkAgreementId is { } faId && !grant.Contract.HasValue)
        {
            if (evidence.CurrentContractId != null || evidence.FrameworkAgreementId != faId || evidence.RootRequestId != grant.Root || evidence.AgreedTotalAmount is not { } agreedTotal)
                return Page("<h1>Liên kết không còn hiệu lực</h1>", 404);

            remaining = agreedTotal - (await gateway.PaidForRequest(grant.Root, ct) ?? 0);
            var pending = await db.PaymentTransactions.AsNoTracking()
                .Where(p => p.RequestId == grant.Root && p.ContractId == null && p.Purpose == PaymentPurpose.FinalPayment &&
                    (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Expired))
                .Select(p => new { p.Status, p.GatewayExpiresAt }).FirstOrDefaultAsync(ct);
            pendingRow = pending;
            pendingStatus = pending?.Status;
            pendingExpiresAt = pending?.GatewayExpiresAt;
            body = "<h1>Thanh toán phần còn lại</h1><p>Hợp đồng nguyên tắc <strong>" + Encode(evidence.FrameworkAgreementNumber) + "</strong></p>";
        }
        else
        {
            return Page("<h1>Liên kết không hợp lệ</h1>", 404);
        }

        var verifying = pendingRow is not null && (pendingStatus == PaymentStatus.Expired ||
            pendingExpiresAt is null || pendingExpiresAt <= clock.GetUtcNow());

        if (remaining <= 0)
            return Page(body + "<p>Đã thanh toán.</p>");
        if (!evidence.CanAssessFinalCollection)
            return Page(body + "<p>Hồ sơ hiện chưa đủ điều kiện thu.</p>");

        body += $"<p>Số tiền còn lại <strong>{remaining.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} VND</strong></p>";
        if (verifying)
            return Page(body + "<p>Giao dịch đang chờ đối soát. Hãy mở lại liên kết sau khi có kết quả.</p>");
        if (!vnPay.Value.IsReady)
            return Page(body + "<p>Thanh toán trực tuyến hiện chưa khả dụng. Vui lòng liên hệ bộ phận hỗ trợ.</p>");

        if (pendingRow is null && !FinalPaymentGateway.SupportsAmount(remaining))
            return Page(body + "<p>Số tiền nằm ngoài phạm vi hỗ trợ của VNPay Sandbox. Vui lòng liên hệ bộ phận hỗ trợ.</p>");

        var form = csrf.GetAndStoreTokens(HttpContext);
        var caption = pendingRow is null ? "Thanh toán qua VNPay" : "Tiếp tục giao dịch VNPay";
        return Page(body + $"""
            <form method="post" action="{Encode(Request.PathBase + "/final-payment/start")}">
            <input type="hidden" name="token" value="{Encode(token)}">
            <input type="hidden" name="{Encode(form.FormFieldName)}" value="{Encode(form.RequestToken)}">
            <button type="submit">{caption}</button></form>
            """);
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start([FromForm] string? token, CancellationToken ct)
    {
        try { await csrf.ValidateRequestAsync(HttpContext); }
        catch (AntiforgeryValidationException)
        {
            return Page("<h1>Phiên thanh toán không hợp lệ</h1><p>Hãy mở lại liên kết trong email.</p>", 400);
        }

        var grant = gateway.Parse(token);
        if (grant is null)
            return Page("<h1>Liên kết không hợp lệ</h1>", 404);

        try
        {
            var url = await gateway.Begin(grant, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "", ct);
            SetPrivateHeaders();
            return Redirect(url);
        }
        catch (ConflictException ex) { return Page("<h1>Chưa thể thanh toán</h1><p>" + Encode(ex.Message) + "</p>", 409); }
        catch (NotFoundException) { return Page("<h1>Liên kết không còn hiệu lực</h1>", 404); }
    }
}
