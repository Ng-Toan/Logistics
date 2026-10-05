using Logistics.Application.Customers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/dev/customer-request-eligibility")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class CustomerRequestEligibilityTestController(
    ICustomerService customerService,
    IWebHostEnvironment environment) : ControllerBase
{
    [HttpGet("{customerId:long:min(1)}")]
    public async Task<IActionResult> Check(
        long customerId,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        await customerService.EnsureEligibleForRequestAsync(
            customerId,
            cancellationToken);

        return Ok(new
        {
            customerId,
            eligible = true,
            message = "Customer đang hoạt động và đã xác minh email."
        });
    }
}