using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Payroll;
using Logistics.Infrastructure.Payroll;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DriverOnly)]
[Route("api/driver/me")]
public sealed class DriverSelfController(
    IDriverManagementService driverManagementService,
    DriverPayrollService payrollService) : ControllerBase
{
    [HttpGet("profile")]
    public Task<MyDriverProfileResponse> GetProfile(CancellationToken cancellationToken) =>
        driverManagementService.GetMyProfileAsync(GetAccountId(), cancellationToken);

    [HttpGet("payroll")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public Task<MyDriverPayrollResponse> GetPayroll([FromQuery] string? month, CancellationToken cancellationToken)
    {
        DateOnly? parsedMonth = null;
        if (!string.IsNullOrWhiteSpace(month))
        {
            var text = month.Trim();
            if (DateOnly.TryParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ym))
            {
                parsedMonth = ym;
            }
            else if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ymd) && ymd.Day == 1)
            {
                parsedMonth = ymd;
            }
            else
            {
                throw new BadRequestException("Kỳ lương phải có định dạng YYYY-MM (hoặc ngày đầu tháng YYYY-MM-01).");
            }
        }

        return payrollService.GetMyPayrollAsync(GetAccountId(), parsedMonth, cancellationToken);
    }

    private long GetAccountId()
    {
        var accountIdText = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(accountIdText, out var accountId)
            ? accountId
            : throw new UnauthorizedAccessException("Access token không chứa định danh Driver hợp lệ.");
    }
}
