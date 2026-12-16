using System.Reflection;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Logistics.IntegrationTests.Persistence;

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_TEST_DATABASE")))
            Skip = "Set LOGISTICS_TEST_DATABASE to a dedicated test database restored from the SQL reference.";
    }
}

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class EntityMappingPostgreSqlTests
{
    private static NpgsqlConnection CreateConnection()
    {
        var connectionString = Environment.GetEnvironmentVariable("LOGISTICS_TEST_DATABASE")!;
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (settings.Database is null || !(settings.Database.StartsWith("entity_sync_", StringComparison.Ordinal) || settings.Database.StartsWith("test_", StringComparison.Ordinal)))
            throw new InvalidOperationException("Use a dedicated database named entity_sync_* or test_*. Never run these tests against a project database.");
        return new NpgsqlConnection(connectionString);
    }

    private static LogisticsDbContext CreateContext(NpgsqlConnection connection) => new(
        new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).Options);

    [PostgreSqlFact]
    public async Task EveryMappedEntity_CanBeQueriedAgainstTheSqlSchema()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        var method = typeof(EntityMappingPostgreSqlTests).GetMethod(nameof(ReadEntityAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        var entities = db.Model.GetEntityTypes().ToArray();
        Assert.True(entities.Length >= 66, $"Expected at least 66 mapped entities, found {entities.Length}.");
        foreach (var entity in entities)
            await (Task)method.MakeGenericMethod(entity.ClrType).Invoke(null, [db])!;
    }

    private static async Task ReadEntityAsync<TEntity>(LogisticsDbContext db) where TEntity : class =>
        await db.Set<TEntity>().AsNoTracking().Take(1).ToListAsync();

    [PostgreSqlFact]
    public async Task TriggerVersion_IsReturnedAfterEachSave_AndRejectsAStaleWriter()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var first = CreateContext(connection);
        await using var transaction = await first.Database.BeginTransactionAsync();
        try
        {
            var account = new Account
            {
                Username = "mapping." + Guid.NewGuid().ToString("N"),
                PasswordHash = new string('x', 60),
                Role = AccountRole.Driver,
                MustChangePassword = false
            };
            first.Accounts.Add(account);
            await first.SaveChangesAsync();
            Assert.True(account.Id > 0);
            var originalVersion = account.RowVersion;

            await using var second = CreateContext(connection);
            await second.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var stale = await second.Accounts.SingleAsync(row => row.Id == account.Id);

            account.Status = AccountStatus.Locked;
            await first.SaveChangesAsync();
            Assert.Equal(originalVersion + 1, account.RowVersion);
            account.Status = AccountStatus.Active;
            await first.SaveChangesAsync();
            Assert.Equal(originalVersion + 2, account.RowVersion);
            var stored = await first.Accounts.AsNoTracking().SingleAsync(row => row.Id == account.Id);
            Assert.Equal(stored.RowVersion, account.RowVersion);
            Assert.Equal(stored.UpdatedAt, account.UpdatedAt);

            stale.Status = AccountStatus.Locked;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    [PostgreSqlFact]
    public async Task CustomerAndSupplier_CanPersistFalseDespiteTheTrueDatabaseDefault()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var code = Guid.NewGuid().ToString("N")[..20];
            var customer = new Customer
            {
                CustomerCode = code, CustomerName = "Mapping test", Type = CustomerType.Individual,
                Phone = "0900000000", Email = code + "@example.invalid", IsActive = false
            };
            var supplier = new Supplier
            {
                SupplierCode = code, SupplierName = "Mapping test", Phone = "0900000000",
                Address = "Mapping test address", IsActive = false
            };
            db.AddRange(customer, supplier);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.False((await db.Customers.SingleAsync(row => row.Id == customer.Id)).IsActive);
            Assert.False((await db.Suppliers.SingleAsync(row => row.Id == supplier.Id)).IsActive);
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }
}
