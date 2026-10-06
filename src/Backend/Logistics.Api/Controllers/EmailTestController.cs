using Logistics.Application.Abstractions.Email;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Logistics.Infrastructure.Email;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/dev/email-test")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class EmailTestController(
    IEmailSender emailSender,
    IOptions<SmtpOptions> smtpOptions,
    IWebHostEnvironment environment) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Send(
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        await emailSender.SendAsync(
            smtpOptions.Value.FromEmail,
            "Logistics - Kiểm tra gửi email",
            """
            <h2>Gửi email thử từ Logistics</h2>
            <p>Backend đã gửi email này qua MailKit và Brevo.</p>
            """,
            cancellationToken);

        return Ok(new
        {
            message = "Brevo đã tiếp nhận email gửi thử."
        });
    }
}