using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Drivers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.Staff;

[Collection(PostgreSqlCollection.Name)]
public sealed class StaffWorkspaceMigrationTests
{
    [DbUpFact]
    public async Task ExpiryWorkerLocksOnlyExpiredStaffAndRevokesTheirRefreshTokensOnce()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(owned.ConnectionString).Options);
        var now = DateTimeOffset.UtcNow;
        var expired = Staff("expired-staff", now.AddMinutes(-1));
        var current = Staff("current-staff", now.AddMinutes(10));
        db.Accounts.AddRange(expired, current);
        db.RefreshTokens.AddRange(Token(expired), Token(current));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new TemporaryPasswordExpiryService(db, TimeProvider.System);

        Assert.Equal(1, await service.LockExpiredAccountsAsync(default));
        Assert.Equal(0, await service.LockExpiredAccountsAsync(default));

        var accounts = await db.Accounts.AsNoTracking().ToDictionaryAsync(a => a.Id);
        Assert.Equal(AccountStatus.Locked, accounts[expired.Id].Status);
        Assert.Equal(AccountStatus.Active, accounts[current.Id].Status);
        var tokens = await db.RefreshTokens.AsNoTracking().ToDictionaryAsync(t => t.AccountId);
        Assert.NotNull(tokens[expired.Id].RevokedAt);
        Assert.Null(tokens[current.Id].RevokedAt);
        var audit = Assert.Single(await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == "STAFF_TEMP_PASSWORD_EXPIRED").ToListAsync());
        Assert.Equal(AuditActorType.System, audit.ActorType);
        Assert.Equal("ACCOUNT", audit.EntityType);
        Assert.Equal(expired.Id, audit.EntityId);

        Account Staff(string username, DateTimeOffset expiry) => new()
        {
            Username = username, PasswordHash = "synthetic-test-fixture-not-an-authentication-credential",
            Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = true,
            TemporaryPasswordExpiresAt = expiry, CreatedAt = now, UpdatedAt = now
        };

        RefreshToken Token(Account account) => new()
        {
            Account = account, TokenHash = $"synthetic-refresh-fixture-{account.Username}-{Guid.NewGuid():N}",
            CreatedAt = now.AddHours(-1), ExpiresAt = now.AddDays(1)
        };
    }

    [DbUpFact]
    public async Task Forward_migration_preserves_existing_staff_without_inventing_a_profile()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var catalog = new MigrationCatalog();
        var staffMigration = Assert.Single(catalog.Scripts, s => s.Name.Contains("LOG_41", StringComparison.Ordinal));
        var previous = new MigrationCatalog(catalog.Scripts.TakeWhile(s => s.Name != staffMigration.Name), catalog.ExpectedLegacySchemaHash);
        owned.Run(previous, MigrationOperation.Bootstrap);
        long id;
        await using (var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options))
        {
            var account = new Account { Username = "legacy-staff", PasswordHash = "fixture-only-not-an-authentication-credential",
                Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = false };
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
            id = account.Id;
        }
        owned.Run(catalog, MigrationOperation.Migrate);
        await using (var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options))
        {
            Assert.Equal("legacy-staff", (await db.Accounts.SingleAsync(a => a.Id == id)).Username);
            Assert.Empty(await db.StaffProfiles.ToListAsync());
            Assert.Empty(await db.StaffNotificationReads.ToListAsync());
        }
        Assert.Empty(owned.Run(catalog, MigrationOperation.Status).Pending);
    }
}
