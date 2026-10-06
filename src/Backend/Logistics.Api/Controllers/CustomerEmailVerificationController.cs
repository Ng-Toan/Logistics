using System.Text;
using System.Text.Encodings.Web;
using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route("customer/verify-email")]
public sealed class CustomerEmailVerificationController(
    ICustomerService customerService,
    IAntiforgery antiforgery) : ControllerBase
{
    [HttpGet]
    [HttpGet]
    public IActionResult ShowConfirmation(
    [FromQuery] string? token,
    [FromQuery] string? decision)
    {
        SetPrivacyHeaders();

        if (string.IsNullOrWhiteSpace(token)
            || !System.Text.RegularExpressions.Regex.IsMatch(
                token, @"\A[A-Za-z0-9_-]{43}\z"))
        {
            return Content(
                """
            <!doctype html>
            <html lang="vi">
            <head>
                <meta charset="utf-8">
                <meta name="viewport"
                      content="width=device-width, initial-scale=1">
                <title>Liên kết không hợp lệ</title>
            </head>
            <body>
                <h1>Liên kết không hợp lệ</h1>
                <p>Vui lòng mở đầy đủ liên kết trong email
                   hoặc liên hệ Admin để gửi lại email.</p>
            </body>
            </html>
            """,
                "text/html",
                Encoding.UTF8);
        }

        // Link chỉ có token sẽ mở trang xác nhận đồng ý.
        // Chưa thay đổi dữ liệu ở bước GET.
        var selectedDecision = decision ?? "ACCEPT";

        if (selectedDecision is not ("ACCEPT" or "REJECT"))
        {
            return Content(
                """
            <!doctype html>
            <html lang="vi">
            <head>
                <meta charset="utf-8">
                <title>Lựa chọn không hợp lệ</title>
            </head>
            <body>
                <h1>Lựa chọn không hợp lệ</h1>
                <p>Vui lòng mở lại liên kết trong email.</p>
            </body>
            </html>
            """,
                "text/html",
                Encoding.UTF8);
        }

        var tokens = antiforgery.GetAndStoreTokens(HttpContext);

        var encodedToken = HtmlEncoder.Default.Encode(token);
        var encodedDecision = HtmlEncoder.Default.Encode(selectedDecision);
        var fieldName = HtmlEncoder.Default.Encode(tokens.FormFieldName);
        var formToken = HtmlEncoder.Default.Encode(
            tokens.RequestToken ?? string.Empty);

        var buttonText = selectedDecision == "ACCEPT"
            ? "Xác nhận đồng ý"
            : "Xác nhận từ chối";

        var description = selectedDecision == "ACCEPT"
            ? "Bạn muốn xác minh địa chỉ email cho hồ sơ Customer?"
            : "Bạn muốn từ chối xác minh? Email sẽ vẫn chưa được xác minh.";

        var html = $"""
        <!doctype html>
        <html lang="vi">
        <head>
            <meta charset="utf-8">
            <meta name="viewport"
                  content="width=device-width, initial-scale=1">
            <title>Xác nhận email — Logistics</title>
        </head>
        <body>
            <main>
                <h1>Xác nhận email</h1>
                <p>{description}</p>
                <form method="post" action="/customer/verify-email">
                    <input type="hidden"
                           name="Token" value="{encodedToken}">
                    <input type="hidden"
                           name="Decision" value="{encodedDecision}">
                    <input type="hidden"
                           name="{fieldName}" value="{formToken}">
                    <button type="submit">{buttonText}</button>
                </form>
            </main>
        </body>
        </html>
        """;

        return Content(html, "text/html", Encoding.UTF8);
    }

    [HttpPost]
    public async Task<IActionResult> Process(
        [FromForm] CustomerEmailVerificationDecisionRequest request,
        CancellationToken cancellationToken)
    {
        SetPrivacyHeaders();

        try
        {
            await antiforgery.ValidateRequestAsync(HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return BadRequest(
                "Phiên xác nhận không hợp lệ. "
                + "Hãy mở lại liên kết trong email.");
        }

        var result = await customerService.ProcessEmailVerificationAsync(
            request, cancellationToken);

        var message = result switch
        {
            CustomerEmailVerificationResult.Verified =>
                "Email đã được xác minh thành công.",

            CustomerEmailVerificationResult.Declined =>
                "Bạn đã từ chối xác minh. Liên kết này đã bị vô hiệu.",

            CustomerEmailVerificationResult.InvalidToken =>
                "Liên kết không hợp lệ hoặc đã bị vô hiệu. "
                + "Vui lòng liên hệ Admin để gửi lại email.",

            CustomerEmailVerificationResult.ExpiredToken =>
                "Liên kết đã hết hạn. "
                + "Vui lòng liên hệ Admin để gửi lại email.",

            CustomerEmailVerificationResult.AlreadyUsed =>
                "Email đã được xác minh trước đó. "
                + "Liên kết này đã được sử dụng và không thể sử dụng lại.",

            CustomerEmailVerificationResult.AlreadyVerified =>
                "Email đã được xác minh trước đó.",

            CustomerEmailVerificationResult.CustomerInactive =>
                "Customer đã ngừng sử dụng. Vui lòng liên hệ Admin.",

            _ => "Không thể xử lý yêu cầu xác minh."
        };

        var encodedMessage = HtmlEncoder.Default.Encode(message);

        var html = $"""
            <!doctype html>
            <html lang="vi">
            <head>
                <meta charset="utf-8">
                <meta name="viewport"
                      content="width=device-width, initial-scale=1">
                <title>Kết quả xác minh — Logistics</title>
            </head>
            <body>
                <main>
                    <h1>Kết quả xác minh email</h1>
                    <p>{encodedMessage}</p>
                    <p>Bạn có thể đóng cửa sổ này.</p>
                </main>
            </body>
            </html>
            """;

        return Content(html, "text/html", Encoding.UTF8);
    }

    private void SetPrivacyHeaders()
    {
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}