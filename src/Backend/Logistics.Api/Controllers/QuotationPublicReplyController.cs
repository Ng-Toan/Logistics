using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[AllowAnonymous]
[Route("quotation-response")]
public sealed class QuotationPublicReplyController(IAntiforgery antiforgery) : ControllerBase
{
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
    private static bool ValidToken(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{43}\z");

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? token, CancellationToken ct)
    {
        Privacy();
        if (!ValidToken(token)) return Page("Liên kết không hợp lệ.", 400);
        // Missing integration is explicit; never substitute a fake successful service.
        var service = HttpContext.RequestServices.GetService<IQuotationPublicReplyService>();
        if (service is null) return Page("Chức năng phản hồi báo giá chưa được tích hợp. Vui lòng liên hệ Admin.", 503);
        var data = await service.ReadAsync(token!, ct);
        if (data is null) return Page("Liên kết không hợp lệ hoặc không còn khả dụng.", 404);
        return Render(data, token!);
    }

    private ContentResult Render(QuotationPublicPage data, string token, string? comment = null, string? error = null)
    {
        var body = new StringBuilder(QuotationSheetTemplate.Body(data))
            .Append("<p>").Append(E(data.Notice)).Append("</p>");
        if (error is not null) body.Append("<p role=\"alert\" style=\"color:#b91c1c\">").Append(E(error)).Append("</p>");
        if (data.CanReply)
        {
            var csrf = antiforgery.GetAndStoreTokens(HttpContext);
            body.Append("<form method=\"post\" class=\"review-action\" action=\"").Append(E(Request.PathBase + "/quotation-response"))
                .Append("\"><input type=\"hidden\" name=\"token\" value=\"").Append(E(token))
                .Append("\"><input type=\"hidden\" name=\"").Append(E(csrf.FormFieldName)).Append("\" value=\"")
                .Append(E(csrf.RequestToken)).Append("\"><label for=\"comment\">Lý do (bắt buộc khi từ chối/yêu cầu sửa)</label>")
                .Append("<textarea id=\"comment\" name=\"Comment\" rows=\"4\">").Append(E(comment)).Append("</textarea>")
                .Append("<button name=\"Decision\" value=\"ACCEPTED\">Xác nhận chấp nhận</button> ")
                .Append("<button name=\"Decision\" value=\"REJECTED\">Xác nhận từ chối</button> ")
                .Append("<button name=\"Decision\" value=\"REVISION_REQUESTED\">Yêu cầu chỉnh sửa</button></form>");
        }
        return Html(body.ToString(), error is null ? 200 : 400);
    }

    [HttpPost]
    public async Task<IActionResult> Post([FromForm] string? token, [FromForm] QuotationReplyRequest input, CancellationToken ct)
    {
        Privacy();
        try { await antiforgery.ValidateRequestAsync(HttpContext); }
        catch (AntiforgeryValidationException) { return Page("Phiên xác nhận không hợp lệ. Hãy mở lại liên kết trong email.", 400); }
        var errors = new List<ValidationResult>();
        if (!ValidToken(token)) return Page("Liên kết không hợp lệ.", 400);
        var validInput = Validator.TryValidateObject(input, new(input), errors, true);
        var service = HttpContext.RequestServices.GetService<IQuotationPublicReplyService>();
        if (service is null) return Page("Chức năng phản hồi báo giá chưa được tích hợp. Vui lòng liên hệ Admin.", 503);
        if (!validInput)
        {
            var data = await service.ReadAsync(token!, ct);
            var message = "Dữ liệu không hợp lệ. " + string.Join(" ", errors.Select(e => e.ErrorMessage));
            return data is null ? Page(message, 400) : Render(data, token!, input.Comment, message);
        }
        var result = await service.ReplyAsync(token!, input, ct);
        return result switch
        {
            QuotationPublicReplyResult.Recorded => Page("Đã ghi nhận phản hồi của bạn.", 200),
            QuotationPublicReplyResult.Replayed => Page("Phản hồi này đã được ghi nhận trước đó.", 200),
            QuotationPublicReplyResult.Conflict => Page("Báo giá đã có quyết định khác hoặc đang được xử lý đồng thời. Hãy tải lại để kiểm tra.", 409),
            _ => Page("Liên kết không hợp lệ, hết hạn hoặc báo giá không còn khả dụng.", 410)
        };
    }

    private void Privacy()
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
    }
    private ContentResult Page(string message, int status) => Html("<h1>Phản hồi báo giá</h1><p>" + E(message) + "</p>", status);
    private static ContentResult Html(string body, int status) => new()
    {
        StatusCode = status, ContentType = "text/html; charset=utf-8",
        Content = QuotationSheetTemplate.Document(body, "Phản hồi báo giá")
    };
}
