using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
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
    public async Task Forward_migration_preserves_existing_staff_without_inventing_a_profile()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var catalog = new MigrationCatalog();
        var staffMigration = Assert.Single(catalog.Scripts, s => s.Name.Contains("LOG_41", StringComparison.Ordinal));
        var previous = new MigrationCatalog(catalog.Scripts.Where(s => s.Name != staffMigration.Name), catalog.ExpectedLegacySchemaHash);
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
