using System.Security.Claims;
using Logistics.Contracts.Payroll;
using Logistics.Infrastructure.Payroll;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/driver-payroll")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class DriverPayrollController(DriverPayrollService payroll) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<DriverPayrollRow>> List(DateOnly month, CancellationToken ct) => payroll.ListAsync(month, ct);

    [HttpGet("{driverId:long}")]
    public Task<DriverPayrollDetail> Detail(long driverId, DateOnly month, CancellationToken ct) =>
        payroll.DetailAsync(driverId, month, ct);

    [HttpPost("{driverId:long}/salary-rates")]
    public Task<DriverPayrollDetail> SetSalary(long driverId, DateOnly month, SaveDriverSalaryRate input, CancellationToken ct) =>
        payroll.SetSalaryAsync(driverId, month, input, Actor(), ct);

    [HttpPut("{driverId:long}/attendance")]
    public Task<DriverPayrollDetail> Attendance(long driverId, DateOnly month, SavePayrollAttendance input, CancellationToken ct) =>
        payroll.SaveAttendanceAsync(driverId, month, input, Actor(), ct);

    [HttpPost("{driverId:long}/confirm-week")]
    public Task<DriverPayrollDetail> ConfirmWeek(long driverId, DateOnly month, ConfirmPayrollWeek input, CancellationToken ct) =>
        payroll.ConfirmWeekAsync(driverId, month, input.WeekStart, Actor(), ct);

    [HttpPut("{driverId:long}/draft")]
    public Task<DriverPayrollDetail> Draft(long driverId, DateOnly month, SavePayrollDraft input, CancellationToken ct) =>
        payroll.SaveDraftAsync(driverId, month, input, Actor(), ct);

    [HttpPost("{driverId:long}/approve")]
    public Task<DriverPayrollDetail> Approve(long driverId, DateOnly month, PayrollVersionCommand input, CancellationToken ct) =>
        payroll.ChangeStateAsync(driverId, month, input, "APPROVED", Actor(), ct);

    [HttpPost("{driverId:long}/reopen")]
    public Task<DriverPayrollDetail> Reopen(long driverId, DateOnly month, PayrollVersionCommand input, CancellationToken ct) =>
        payroll.ChangeStateAsync(driverId, month, input, "DRAFT", Actor(), ct);

    [HttpPost("{driverId:long}/paid")]
    public Task<DriverPayrollDetail> Paid(long driverId, DateOnly month, PayrollVersionCommand input, CancellationToken ct) =>
        payroll.ChangeStateAsync(driverId, month, input, "PAID", Actor(), ct);

    [HttpPost("{driverId:long}/supplements")]
    public Task<DriverPayrollDetail> Supplement(long driverId, DateOnly month, AddPayrollSupplement input, CancellationToken ct) =>
        payroll.SupplementAsync(driverId, month, input, Actor(), ct);

    private long Actor() => long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue("sub") ?? throw new UnauthorizedAccessException());
}
