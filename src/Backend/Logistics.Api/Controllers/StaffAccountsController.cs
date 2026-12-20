using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/staff-accounts")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class StaffAccountsController(IStaffAccountService accounts) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<StaffAccountResponse>> List(CancellationToken ct) => accounts.ListAsync(ct);

    [HttpGet("{id:long:min(1)}")]
    public Task<StaffAccountResponse> Get(long id, CancellationToken ct) => accounts.ReadAsync(id, ct);

    [HttpPost]
    public async Task<ActionResult<StaffAccountResponse>> Create(CreateStaffRequest input, CancellationToken ct)
    {
        var created = await accounts.CreateAsync(input, ct);
        return CreatedAtAction(nameof(Get), new { id = created.AccountId }, created);
    }

    [HttpPost("{id:long:min(1)}/lock")]
    public Task<StaffAccountResponse> Lock(long id, StaffAccountChangeRequest input, CancellationToken ct)
        => accounts.LockAsync(id, input, ct);

    [HttpPut("{id:long:min(1)}")]
    public Task<StaffAccountResponse> Update(long id, UpdateStaffProfileRequest input, CancellationToken ct)
        => accounts.UpdateAsync(id, input, ct);

    [HttpPost("{id:long:min(1)}/reset-password")]
    public Task<StaffAccountUnlockResponse> Reset(long id, ResetStaffPasswordRequest input, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return accounts.ResetPasswordAsync(id, input, ct);
    }

    [HttpPost("{id:long:min(1)}/unlock")]
    public Task<StaffAccountUnlockResponse> Unlock(long id, StaffAccountChangeRequest input, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return accounts.UnlockAsync(id, input, ct);
    }
}
