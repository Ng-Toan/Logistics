using System.ComponentModel.DataAnnotations;
using Logistics.Application.Customers;
using Logistics.Application.Staff;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Staff;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/customers")]
public sealed class CustomersController(
    ICustomerService customerService,
    ILogger<CustomersController> logger) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CustomerResponse>>> GetList(
        CancellationToken cancellationToken)
    {
        var customers = await customerService.GetListAsync(
            cancellationToken);

        return Ok(customers);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<CustomerResponse>> GetById(
        long id,
        CancellationToken cancellationToken)
    {
        var customer = await customerService.GetByIdAsync(
            id, cancellationToken);

        return Ok(customer);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("lookup")]
    public Task<IReadOnlyList<CustomerLookupItem>> Lookup([FromQuery] string? search,
        [FromServices] IStaffCustomerLookup lookup, CancellationToken ct) => lookup.SearchAsync(search, ct);

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost]
    public async Task<ActionResult<CreateCustomerResponse>> Create(
        CreateCustomerRequest request,
        CancellationToken cancellationToken)
    {
        var customer = await customerService.CreateAsync(
            request, cancellationToken);
        if (User?.IsInRole("Staff") == true)
            return StatusCode(StatusCodes.Status201Created,
                new CreateCustomerResponse(customer, false, "Đã tạo khách hàng. Admin gửi liên kết xác minh."));

        var emailSent = false;
        var message = "Đã tạo Customer và gửi email xác minh.";

        try
        {
            await customerService.SendVerificationEmailAsync(
                customer.Id, cancellationToken);

            emailSent = true;
        }
        catch (OptionsValidationException)
        {
            logger.LogWarning("Cấu hình email xác minh chưa sẵn sàng cho Customer {CustomerId}.",customer.Id);
            message = "Đã tạo Customer nhưng chưa gửi được email xác minh. "
                + "Admin cần kiểm tra cấu hình và gửi lại.";
        }
        catch (Exception exception)
            when (exception is AuthenticationException
                or SmtpCommandException
                or SmtpProtocolException
                or System.IO.IOException
                or System.Net.Sockets.SocketException)
        {
            logger.LogError(
                exception,
                "Không gửi được email xác minh cho Customer {CustomerId}.",
                customer.Id);

            message = "Đã tạo Customer nhưng chưa gửi được email xác minh. "
                + "Admin cần kiểm tra cấu hình và gửi lại.";
        }

        var response = new CreateCustomerResponse(
            customer,
            emailSent,
            message);

        return CreatedAtAction(
            nameof(GetById),
            new { id = customer.Id },
            response);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("{id:long:min(1)}")]
    public async Task<ActionResult<CustomerResponse>> Update(
        long id,
        UpdateCustomerRequest request,
        CancellationToken cancellationToken)
    {
        var customer = await customerService.UpdateAsync(
            id, request, cancellationToken);

        return Ok(customer);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("{id:long:min(1)}")]
    public async Task<IActionResult> Deactivate(
        long id,
        [FromQuery, Required,
         Range(typeof(long), "0", "9223372036854775807")]
        long? rowVersion,
        CancellationToken cancellationToken)
    {
        await customerService.DeactivateAsync(
            id, rowVersion!.Value, cancellationToken);

        return NoContent();
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/verification-email")]
    public async Task<IActionResult> SendVerificationEmail(
        long id,
        CancellationToken cancellationToken)
    {
        try
        {
            await customerService.SendVerificationEmailAsync(id, cancellationToken);
        }
        catch (OptionsValidationException)
        {
            return Problem(statusCode:StatusCodes.Status503ServiceUnavailable,
                title:"Email xác minh chưa sẵn sàng",detail:"Cấu hình gửi email chưa hợp lệ; kiểm tra SMTP trước khi gửi lại.");
        }
        catch (Exception error) when(error is AuthenticationException or SmtpCommandException or SmtpProtocolException
            or System.IO.IOException or System.Net.Sockets.SocketException)
        {
            return Problem(statusCode:StatusCodes.Status503ServiceUnavailable,
                title:"Chưa xác nhận được kết quả gửi email",detail:"Kiểm tra hộp thư và kết nối SMTP trước khi gửi lại; không tự coi email đã được gửi.");
        }

        return Ok(new
        {
            message = "Brevo đã tiếp nhận email xác minh."
        });
    }
}
