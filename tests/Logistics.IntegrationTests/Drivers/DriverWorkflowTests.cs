using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Authentication;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Drivers;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Drivers;

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class DriverWorkflowTests
{
    private static async Task<CreateDriverRequest> Request(WeekOneDatabase fixture, string? email = null, string? phone = null, string? license = null)
    {
        await using var scope = fixture.Scope();
        var options = await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().GetVehicleTypeOptionsAsync();
        var vehicle = options.FirstOrDefault() ?? throw new InvalidOperationException("Dedicated test database requires an active vehicle type.");
        return new()
        {
            VehicleTypeId = vehicle.Id,
            Email = email ?? fixture.Prefix + "@example.invalid", FullName = "  Test Driver  ",
            Phone = phone ?? "09"+Random.Shared.Next(0,100000000).ToString("D8",System.Globalization.CultureInfo.InvariantCulture),
            LicenseNumber = license ?? Random.Shared.NextInt64(100000000000,999999999999).ToString(System.Globalization.CultureInfo.InvariantCulture), TemporaryPassword = WeekOneDatabase.Password,
            LicenseExpiresAt = DateOnly.FromDateTime(fixture.Clock.GetUtcNow().AddYears(1).DateTime),
            HiredAt = DateOnly.FromDateTime(fixture.Clock.GetUtcNow().DateTime)
        };
    }

    [PostgreSqlFact]
    public async Task CreateProducesDriverCodeAndRestrictedAccount_ListsBySearchAndFilters()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var adminId = await fixture.AdminIdAsync();
        await using var scope = fixture.Scope();
        var service = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
        var created = (await service.CreateDriverAsync(await Request(fixture), adminId)).Driver;
        Assert.Equal($"DRV{created.Id:D6}", created.DriverCode);
        Assert.Equal("Test Driver", created.FullName);
        Assert.True(created.MustChangePassword); Assert.Equal(fixture.Clock.GetUtcNow().AddHours(24), created.TemporaryPasswordExpiresAt);
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var login = await auth.LoginAsync(new LoginRequest { Username = created.Username, Password = WeekOneDatabase.Password }, AccountRole.Driver, new(null, null, null));
        Assert.True(login.MustChangePassword); Assert.Null(login.RefreshToken);
        Assert.Equal(created.Id, Assert.Single(await service.GetDriversAsync(fixture.Prefix.ToUpperInvariant(), "ACTIVE", "ACTIVE", null)).Id);
        Assert.Empty(await service.GetDriversAsync(fixture.Prefix, "LOCKED", null, null));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("phone")]
    [InlineData("email")]
    [InlineData("license")]
    [InlineData("password")]
    [InlineData("vehicle")]
    public async Task InvalidCreateIsRejectedBeforeDatabaseWrite(string field)
    {
        // No DB needed: real production validation must finish before any query/transaction.
        var services = new ServiceCollection().AddLogging().AddInfrastructure(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=test_validation;Username=unused" }).Build());
        using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
        var request = new CreateDriverRequest
        {
            FullName = field == "name" ? "x" : "Test Driver", Phone = field == "phone" ? "abc" : "0901234567",
            Email = field == "email" ? "bad" : "valid@example.invalid", LicenseNumber = field == "license" ? "" : "123456789012",
            TemporaryPassword = field == "password" ? "short" : WeekOneDatabase.Password,
            LicenseExpiresAt = DateOnly.MaxValue, VehicleTypeId = field == "vehicle" ? null : 10
        };
        var error = await Assert.ThrowsAsync<ValidationException>(() => scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(request, 1));
        var expected = field switch { "name" => "FullName", "phone" => "Phone", "email" => "Email", "license" => "LicenseNumber", "vehicle" => "VehicleTypeId", _ => "TemporaryPassword" };
        Assert.Contains(expected, error.Errors.Keys);
    }

    [PostgreSqlFact]
    public async Task DuplicateLicenseRollsBackNewAccount_NoPartialDriver()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var adminId = await fixture.AdminIdAsync(); var original = await Request(fixture);
        await using (var scope = fixture.Scope())
            await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(original, adminId);
        var duplicate = await Request(fixture, fixture.Prefix + "-other@example.invalid", license: original.LicenseNumber);
        await using (var scope = fixture.Scope())
            await Assert.ThrowsAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(duplicate, adminId));
        await using var read = fixture.Scope(); var db = read.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        Assert.False(await db.Accounts.AnyAsync(a => a.Username == duplicate.Email));
        Assert.Equal(1, await db.Drivers.CountAsync(d => d.Email != null && d.Email.StartsWith(fixture.Prefix)));
    }

    [PostgreSqlFact]
    public async Task LockRevokesRefresh_UnlockIssuesNewTemporaryPasswordAndKeepsNotReady()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync(); var adminId = await fixture.AdminIdAsync();
        long driverId, accountId;
        await using (var scope = fixture.Scope())
        {
            var created = (await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().CreateDriverAsync(await Request(fixture), adminId)).Driver;
            driverId = created.Id; accountId = created.AccountId;
            await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().ChangeTemporaryPasswordAsync(accountId,
                new ChangePasswordRequest { CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" }, new(null, null, null));
        }
        await using (var scope = fixture.Scope())
        {
            var locked = await scope.ServiceProvider.GetRequiredService<IDriverManagementService>().LockDriverAccountAsync(driverId, new() { Reason = "test lock" }, adminId);
            Assert.Equal("LOCKED", locked.Driver.AccountStatus);
            var tokens = await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().RefreshTokens.AsNoTracking().Where(t => t.AccountId == accountId).ToListAsync();
            Assert.Single(tokens); Assert.All(tokens, t => Assert.NotNull(t.RevokedAt));
        }
        await using (var scope = fixture.Scope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            var unlocked = await service.UnlockDriverAccountAsync(driverId, new() { Reason = "test unlock" }, adminId);
            Assert.Equal("ACTIVE", unlocked.Driver.AccountStatus); Assert.True(unlocked.Driver.MustChangePassword);
             Assert.Equal(20, unlocked.NewTemporaryPassword!.Length);
            var login = await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().LoginAsync(new LoginRequest { Username = unlocked.Driver.Username, Password = unlocked.NewTemporaryPassword }, AccountRole.Driver, new(null, null, null));
            Assert.True(login.MustChangePassword); Assert.Null(login.RefreshToken);
            await Assert.ThrowsAsync<BusinessRuleException>(() => service.UnlockDriverAccountAsync(driverId, new() { Reason = "again" }, adminId));
        }
    }

    [PostgreSqlFact]
    public async Task ReadinessRequiresVehicleAfterTemporaryPasswordHasBeenChanged()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync(); var adminId = await fixture.AdminIdAsync();
        await using var scope = fixture.Scope(); var service = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
        var driver = (await service.CreateDriverAsync(await Request(fixture), adminId)).Driver;
        // Existing profiles may lose their vehicle assignment; creation may not omit it.
        await service.UpdateDriverAsync(driver.Id, new UpdateDriverRequest
        {
            FullName = driver.FullName, Phone = driver.Phone, Email = driver.Email!, LicenseNumber = driver.LicenseNumber,
            LicenseExpiresAt = driver.LicenseExpiresAt, HiredAt = driver.HiredAt, VehicleTypeId = null
        }, adminId);
        await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().ChangeTemporaryPasswordAsync(driver.AccountId,
            new ChangePasswordRequest { CurrentPassword = WeekOneDatabase.Password, NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" }, new(null, null, null));
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var stored = await db.Drivers.Include(d => d.Account).SingleAsync(d => d.Id == driver.Id);
        Assert.Null(stored.VehicleTypeId);
        Assert.Equal(DriverEmploymentStatus.Active, stored.EmploymentStatus);
        Assert.Equal(AccountStatus.Active, stored.Account.Status);
        Assert.False(stored.Account.MustChangePassword);
        Assert.False(await db.TripAssignments.AnyAsync(a => a.DriverId == driver.Id && a.IsCurrent));

    }

    [PostgreSqlFact]
    public async Task BlankLockReasonDoesNotMutateAccount()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync(); var adminId = await fixture.AdminIdAsync();
        await using var scope = fixture.Scope(); var service = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
        var driver = (await service.CreateDriverAsync(await Request(fixture), adminId)).Driver;
        await Assert.ThrowsAsync<ValidationException>(() => service.LockDriverAccountAsync(driver.Id, new() { Reason = " " }, adminId));
        Assert.Equal("ACTIVE", (await service.GetDriverAsync(driver.Id)).AccountStatus);
    }

    [PostgreSqlFact]
    public async Task MissingDriverProfileAndMissingDriverAreRejected()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync(); var adminId = await fixture.AdminIdAsync();
        await using var scope = fixture.Scope(); var service = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetMyProfileAsync(adminId));
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetDriverAsync(long.MaxValue));
    }
}
