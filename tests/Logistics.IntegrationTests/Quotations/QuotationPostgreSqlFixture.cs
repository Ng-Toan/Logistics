using System.Text;
using System.Text.Json;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Quotations;

public sealed class Log25PostgreSqlWriteFactAttribute : FactAttribute
{
    public Log25PostgreSqlWriteFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_TEST_DATABASE"))
            || Environment.GetEnvironmentVariable("LOGISTICS_LOG25_ALLOW_WRITE_TESTS") != "YES")
            Skip = "Requires dedicated LOGISTICS_LOG25_TEST_DATABASE plus explicit LOGISTICS_LOG25_ALLOW_WRITE_TESTS=YES; never application/team DB.";
    }
}

// Used only by opt-in PostgreSQL facts. No host, workers, SMTP, keyring or migrations start.
// All synthetic fixture rows are retained in the explicitly selected dedicated DB.
internal sealed class QuotationPostgreSqlFixture
{
    private string _connection = "";
    public long Actor { get; private set; }
    public long RequestId { get; private set; }
    public Clock Time { get; } = new();
    public TestProtector Protector { get; } = new();
    public IOptions<QuotationDeliveryOptions> Options { get; } = Microsoft.Extensions.Options.Options.Create(new QuotationDeliveryOptions
    { Enabled = true, PublicBaseUrl = "https://test.example.invalid", KeyRingPath = "TEST-ONLY-NOT-OPENED" });
    public sealed class Clock : TimeProvider
    {
        private long _ticks = DateTimeOffset.Parse("2030-01-01T00:00:00Z").Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }
    public sealed class TestProtector : IQuotationPayloadProtector
    {
        public void EnsureReady() { }
        public string Protect(string payload) => "TEST:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        public string Unprotect(string payload) => Encoding.UTF8.GetString(Convert.FromBase64String(payload[5..]));
    }
    public sealed class FakeSender(Func<Task>? send = null) : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string email, string subject, string html, CancellationToken ct = default)
        { Interlocked.Increment(ref Calls); return send?.Invoke() ?? Task.CompletedTask; }
    }
    public static async Task<QuotationPostgreSqlFixture> Create(string? connection = null)
    {
        var settings = QuotationTestDatabaseGuard.Validate(connection ?? Environment.GetEnvironmentVariable("LOGISTICS_LOG25_TEST_DATABASE"));
        var fixture = new QuotationPostgreSqlFixture { _connection = settings.ConnectionString };
        await using var db = await fixture.Db();
        await using (var cmd = db.Database.GetDbConnection().CreateCommand())
        {
            cmd.CommandText = """
                SELECT current_setting('server_version_num')::int/10000=18
                    AND to_regclass('public.quotation_email_outbox') IS NOT NULL
                    AND to_regclass('public.quotation_email_attempts') IS NOT NULL
                    AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                        AND table_name='quotations' AND column_name='pricing_rule_id' AND is_nullable='YES')
                    AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                        AND table_name='transport_requests' AND column_name='deleted_at')
                    AND EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid=to_regclass('public.quotation_charge_items')
                        AND conname='ck_quote_charge_amount' AND pg_get_constraintdef(oid) ~ 'round\(.+,[[:space:]]*0\)')
                    AND EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid=to_regclass('public.quotation_charge_items')
                        AND conname='ck_quote_whole_vnd')
                """;
            Assert.True((bool)(await cmd.ExecuteScalarAsync())!, "Prepare PostgreSQL18 + reviewed quotation outbox migration manually in dedicated DB.");
        }
        var admin = await db.Accounts.SingleOrDefaultAsync(a => a.Role == AccountRole.Admin);
        if (admin is null)
        {
            admin = new Account { Username = "q25-fixture-admin",
                Role = AccountRole.Admin, Status = AccountStatus.Active, MustChangePassword = false };
            admin.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<Account>()
                .HashPassword(admin, Guid.NewGuid().ToString("N"));
            db.Accounts.Add(admin); await db.SaveChangesAsync();
        }
        Assert.Equal(AccountStatus.Active, admin.Status); fixture.Actor = admin.Id;
        var suffix = Guid.NewGuid().ToString("N");
        var customer = new Customer { CustomerCode = "Q25" + suffix[..20], CustomerName = "Quotation synthetic test",
            Type = CustomerType.Individual, Phone = "0901234567", Email = suffix + "@example.invalid",
            IsActive = true, EmailVerifiedAt = fixture.Time.GetUtcNow(), CreatedAt = fixture.Time.GetUtcNow(), UpdatedAt = fixture.Time.GetUtcNow() };
        db.Customers.Add(customer); await db.SaveChangesAsync();
        // Synthetic approved Request only in test DB; never an application/customer record.
        var request = new TransportRequest { RequestCode = "Q25" + suffix[..20], CustomerId = customer.Id,
            SourceType = TransportRequestSourceType.Manual, RequestType = TransportRequestType.Normal,
            Status = TransportRequestStatus.Approved, ApprovedAt = fixture.Time.GetUtcNow() };
        db.TransportRequests.Add(request); await db.SaveChangesAsync(); fixture.RequestId = request.Id;
        return fixture;
    }
    public async Task<LogisticsDbContext> Db()
    {
        var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(_connection).Options);
        try
        {
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT current_database()";
            var settings = QuotationTestDatabaseGuard.Validate(_connection);
            QuotationTestDatabaseGuard.VerifyConnectedDatabase(settings.Database!, (string?)await command.ExecuteScalarAsync());
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }
    public CreateQuotationDraftRequest Input() => new() { RequestId = RequestId, Items = [new()
    { ClientKey = Guid.NewGuid(), SequenceNumber = 1, ChargeType = "ADJUSTMENT", Description = "Test fee", Quantity = .125m, UnitPrice = 800m }] };
    public async Task<QuotationDetailResponse> CreateDraft(CreateQuotationDraftRequest? input = null, string? key = null)
    {
        input ??= Input(); await using var db = await Db();
        return await new QuotationCommandRunner(db, Time).RunAsync(Actor, "POST", "/api/quotations", key ?? Guid.NewGuid().ToString("N"), input,
            _ => new QuotationDraftService(db, new QuotationReadService(db), Time).CreateAsync(input), default);
    }
    public QuotationDispatchService Dispatch(LogisticsDbContext db, IQuotationReadService? read = null) => new(db,
        new QuotationCommandRunner(db, Time), read ?? new QuotationReadService(db), Protector, Options, Time);
    public async Task<QuotationDispatchResponse> Publish(QuotationDetailResponse draft, string? key = null)
    {
        await using var db = await Db();
        return await Dispatch(db).DispatchAsync(Actor, draft.Quotation.Id, key ?? Guid.NewGuid().ToString("N"),
            new() { RowVersion = draft.Quotation.RowVersion }, false, default);
    }
    public async Task<string> Token(long quote)
    {
        await using var db = await Db();
        var job = await db.QuotationEmailOutbox.SingleAsync(o => o.QuotationId == quote && o.Kind == "INITIAL");
        return JsonSerializer.Deserialize<QuotationEmailPayload>(Protector.Unprotect(job.ProtectedPayload))!.Token;
    }
    public QuotationOutboxProcessor Worker(LogisticsDbContext db, IEmailSender sender)
    {
        // Fixtures retain rows. Limit each worker to this fixture's latest quote,
        // otherwise a previous test's pending job can consume this test's sender.
        var number = db.Quotations.AsNoTracking().Where(q => q.RequestId == RequestId)
            .OrderByDescending(q => q.VersionNumber).Select(q => q.QuotationNumber).First();
        var recipient = db.TransportRequests.Where(r => r.Id == RequestId).Select(r => r.Customer.Email).Single();
        var settings = Microsoft.Extensions.Options.Options.Create(new QuotationDeliveryOptions
        {
            Enabled = true, PublicBaseUrl = Options.Value.PublicBaseUrl, KeyRingPath = Options.Value.KeyRingPath,
            OnlyQuotationNumber = number, OnlyRecipient = recipient
        });
        return new(db, Protector, sender, settings, Time);
    }
}
