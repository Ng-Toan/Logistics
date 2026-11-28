using System.Security.Claims;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/realtime")]
[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly, Roles = nameof(AccountRole.Admin) + "," + nameof(AccountRole.Driver))]
public sealed class RealtimeController(IRealtimeTripService trips, LogisticsDbContext db) : ControllerBase
{
    [HttpGet("trips")]
    public async Task<IActionResult> GetTrips(CancellationToken cancellationToken)
    {
        var accountId = long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var role = await trips.GetRealtimeRoleAsync(accountId, cancellationToken);
        if (role == AccountRole.Admin)
        {
            var items = await db.Trips.AsNoTracking()
                .Where(t => t.Status != TripStatus.Completed)
                .OrderByDescending(t => t.Id)
                .Take(100)
                .Select(t => new { t.Id, t.TripCode, t.Status })
                .ToListAsync(cancellationToken);
            return Ok(items.Select(t => new { t.Id, t.TripCode, Status = t.Status.ToString() }));
        }
        if (role != AccountRole.Driver) return Forbid();
        var assigned = await db.TripAssignments.AsNoTracking()
            .Where(a => a.IsCurrent && a.Driver.AccountId == accountId)
            .OrderByDescending(a => a.Id)
            .Select(a => new { Id = a.TripId, a.Trip.TripCode, a.Trip.Status })
            .ToListAsync(cancellationToken);
        return Ok(assigned.Select(a => new { a.Id, a.TripCode, Status = a.Status.ToString() }));
    }

    [HttpGet("trips/{tripId:long}/snapshot")]
    public Task<TripRealtimeSnapshot> Snapshot(long tripId, CancellationToken cancellationToken) =>
        trips.GetSnapshotAsync(long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), tripId, cancellationToken);

    [HttpPost("location")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<DriverLocationUpdated> Location(DriverLocationRequest input, CancellationToken ct) =>
        trips.RecordLocationAsync(long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : 0, input, ct);
}
