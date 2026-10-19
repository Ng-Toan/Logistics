using Logistics.Application.Abstractions.Email;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Logistics.IntegrationTests.Support;

// No host is started: seeders/workers cannot scan unrelated test data.
// Only rows owned by this random username prefix are removed on disposal.
internal sealed class WeekOneDatabase : IAsyncDisposable
{
    public const string Password = "Test-only-password-123!";
    public string Prefix { get; } = "audit-" + Guid.NewGuid().ToString("N");
    public TestClock Clock { get; } = new();
    public ServiceProvider Services { get; }

    private WeekOneDatabase(string connectionString)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["Jwt:Issuer"] = "audit-tests", ["Jwt:Audience"] = "audit-tests",
            ["Jwt:SigningKey"] = new string('t', 48),
            ["Jwt:AccessTokenMinutes"] = "15", ["Jwt:PasswordChangeTokenMinutes"] = "10",
            ["Jwt:RefreshTokenDays"] = "7", ["Jwt:MaxFailedLoginAttempts"] = "5",
            ["Jwt:LockoutMinutes"] = "15"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(config);
        services.AddSingleton<TimeProvider>(Clock);
        services.AddScoped<IEmailSender, NeverSendEmail>();
        Services = services.BuildServiceProvider();
    }

    public static async Task<WeekOneDatabase> CreateAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LOGISTICS_TEST_DATABASE"));
        if (settings.Database != "test_logistics_week1")
            throw new InvalidOperationException("LOGISTICS_TEST_DATABASE must target test_logistics_week1.");
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_database()", connection);
        if ((string?)await command.ExecuteScalarAsync() != settings.Database)
            throw new InvalidOperationException("Test database identity mismatch.");
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='public.work_schedules'::regclass AND conname='ck_work_schedules_full_week')
                AND EXISTS (SELECT 1 FROM pg_indexes
                WHERE schemaname='public' AND tablename='work_schedules' AND indexname='ux_work_schedules_week')
            """;
        if (await command.ExecuteScalarAsync() is not true)
            throw new InvalidOperationException("Dedicated test database requires baseline + LOG-23 migration; no migration is applied automatically.");
        return new WeekOneDatabase(settings.ConnectionString);
    }

    public AsyncServiceScope Scope() => Services.CreateAsyncScope();
    public async Task<long> AdminIdAsync()
    {
        // The schema permits a single Admin. Provision an ACTIVE Admin in this test
        // database beforehand; never create or mutate an operational Admin here.
        await using var scope = Scope();
        var ids = await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().Accounts.AsNoTracking()
            .Where(a => a.Role == AccountRole.Admin && a.Status == AccountStatus.Active).Select(a => a.Id).ToArrayAsync();
        return ids.Length == 1 ? ids[0]
            : throw new InvalidOperationException("test_logistics_week1 must contain exactly one ACTIVE Admin as audit actor.");
    }
    public async Task<Account> AccountAsync(AccountRole role = AccountRole.Driver, bool temporary = false)
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var account = new Account
        {
            Username = Prefix + "-" + Guid.NewGuid().ToString("N")[..8], Role = role,
            Status = AccountStatus.Active, MustChangePassword = temporary,
            TemporaryPasswordExpiresAt = temporary ? Clock.GetUtcNow().AddHours(24) : null,
            CreatedAt = Clock.GetUtcNow(), UpdatedAt = Clock.GetUtcNow()
        };
        account.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().HashPassword(account, Password);
        db.Accounts.Add(account); await db.SaveChangesAsync();
        return account;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var scope = Scope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            var ids = await db.Accounts.Where(a => a.Username.StartsWith(Prefix)).Select(a => a.Id).ToArrayAsync();
            // Audit history is append-only by schema. Driver operations use the existing
            // test Admin as actor; retain those logs rather than bypassing the trigger.
            await db.RefreshTokens.Where(t => ids.Contains(t.AccountId)).ExecuteDeleteAsync();
            await db.Drivers.Where(d => ids.Contains(d.AccountId)).ExecuteDeleteAsync();
            await db.Accounts.Where(a => ids.Contains(a.Id)).ExecuteDeleteAsync();
            await tx.CommitAsync();
        }
        finally { await Services.DisposeAsync(); }
    }

    internal sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
    private sealed class NeverSendEmail : IEmailSender
    {
        public Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This fixture must never send email.");
    }
}
