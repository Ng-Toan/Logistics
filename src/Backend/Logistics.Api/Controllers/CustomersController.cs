using System.ComponentModel.DataAnnotations;
using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/customers")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class CustomersController(
    ICustomerService customerService,
    ILogger<CustomersController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CustomerResponse>>> GetList(
        CancellationToken cancellationToken)
    {
        var customers = await customerService.GetListAsync(
            cancellationToken);

        return Ok(customers);
    }

    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<CustomerResponse>> GetById(
        long id,
        CancellationToken cancellationToken)
    {
        var customer = await customerService.GetByIdAsync(
            id, cancellationToken);

        return Ok(customer);
    }

    [HttpPost]
    public async Task<ActionResult<CreateCustomerResponse>> Create(
        CreateCustomerRequest request,
        CancellationToken cancellationToken)
    {
        var customer = await customerService.CreateAsync(
            request, cancellationToken);

        var emailSent = false;
        var message = "Đã tạo Customer và gửi email xác minh.";

        try
        {
            await customerService.SendVerificationEmailAsync(
                customer.Id, cancellationToken);

            emailSent = true;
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

    [HttpPost("{id:long:min(1)}/verification-email")]
    public async Task<IActionResult> SendVerificationEmail(
        long id,
        CancellationToken cancellationToken)
    {
        await customerService.SendVerificationEmailAsync(
            id, cancellationToken);

        return Ok(new
        {
            message = "Brevo đã tiếp nhận email xác minh."
        });
    }
}