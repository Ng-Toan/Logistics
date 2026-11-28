using Logistics.Application.Common.Exceptions;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Authentication;
using Logistics.Application.Realtime;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Realtime;

// Actual service/account queries in PostgreSQL; no SignalR fake decides these permissions.
[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class RealtimeServiceAccessTests
{
    [PostgreSqlFact]
    public async Task LockedOrTemporaryAccountCannotObtainRealtimeRole()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var locked = await fixture.AccountAsync(); var temporary = await fixture.AccountAsync(temporary: true);
        await using var scope = fixture.Scope(); var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var account = await db.Accounts.SingleAsync(a => a.Id == locked.Id);
        account.Status = AccountStatus.Locked; await db.SaveChangesAsync();
        var service = scope.ServiceProvider.GetRequiredService<IRealtimeTripService>();
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetRealtimeRoleAsync(locked.Id, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetRealtimeRoleAsync(temporary.Id, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetRealtimeRoleAsync(long.MaxValue, default));
    }

    [PostgreSqlFact]
    public async Task ActiveRolesAreReadFromAccount_MissingTripAndInvalidIdAreRejected()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync(); var driver = await fixture.AccountAsync();
        var adminId = await fixture.AdminIdAsync(); await using var scope = fixture.Scope();
        var service = scope.ServiceProvider.GetRequiredService<IRealtimeTripService>();
        Assert.Equal(AccountRole.Driver, await service.GetRealtimeRoleAsync(driver.Id, default));
        Assert.Equal(AccountRole.Admin, await service.GetRealtimeRoleAsync(adminId, default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureCanViewTripAsync(driver.Id, 0, default));
        await Assert.ThrowsAsync<NotFoundException>(() => service.EnsureCanViewTripAsync(driver.Id, long.MaxValue, default));
    }

    [PostgreSqlFact]
    public async Task UnassignedDriverCannotWriteGpsOrOutbox()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        await using var scope = fixture.Scope();
        var driver = (await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(new()
        {
            Email = fixture.Prefix + "@example.invalid", FullName = "Test Driver",
            Phone = Random.Shared.NextInt64(100000000000, 999999999999).ToString(), LicenseNumber = Guid.NewGuid().ToString("N"),
            LicenseExpiresAt = DateOnly.FromDateTime(fixture.Clock.GetUtcNow().AddYears(1).DateTime),
            TemporaryPassword = WeekOneDatabase.Password
        }, await fixture.AdminIdAsync())).Driver;
        await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().ChangeTemporaryPasswordAsync(driver.AccountId, new()
        { CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" }, new(null, null, null));
        var owner = (await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(new()
        {
            Email = fixture.Prefix + "-owner@example.invalid", FullName = "Assigned Driver",
            Phone = Random.Shared.NextInt64(100000000000, 999999999999).ToString(), LicenseNumber = Guid.NewGuid().ToString("N"),
            LicenseExpiresAt = new DateOnly(2100, 1, 1), TemporaryPassword = WeekOneDatabase.Password
        }, await fixture.AdminIdAsync())).Driver;
        await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().ChangeTemporaryPasswordAsync(owner.AccountId, new()
        { CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" }, new(null, null, null));
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var tripId = await AssignedTripFixture.CreateAsync(db, fixture.Prefix, owner.Id);
        var trip = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripId);
        Assert.Equal(owner.Id, trip.CurrentDriverId);
        var assignment = await db.TripAssignments.AsNoTracking().SingleAsync(a => a.TripId == tripId && a.IsCurrent);
        Assert.Equal(owner.Id, assignment.DriverId); Assert.NotEqual(driver.Id, assignment.DriverId);
        var service = scope.ServiceProvider.GetRequiredService<IRealtimeTripService>();
        await service.EnsureCanViewTripAsync(owner.AccountId, tripId, default);
        var error = await Assert.ThrowsAsync<ForbiddenException>(() => service.RecordLocationAsync(driver.AccountId,
            new(tripId, 10m, 106m, 1m, false, fixture.Clock.GetUtcNow(), Guid.NewGuid()), default));
        Assert.Equal("Driver không được gửi vị trí cho chuyến này.", error.Message);
        Assert.False(await db.GpsLocations.AnyAsync(g => g.TripId == tripId || g.DriverId == driver.Id || g.DriverId == owner.Id));
        Assert.False(await db.GpsRealtimeOutbox.AnyAsync(o => o.GpsLocation.TripId == tripId ||
            o.GpsLocation.DriverId == driver.Id || o.GpsLocation.DriverId == owner.Id));
        await transaction.RollbackAsync();
    }
}
