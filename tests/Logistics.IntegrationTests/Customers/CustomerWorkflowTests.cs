using Logistics.Api.Controllers;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Customers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Customers;

// Uses the same dedicated-database opt-in as the existing PostgreSQL tests.
// Each case uses unique customers; the runner must provide schema + LOG-20 sequence.
[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class CustomerWorkflowTests
{
    private readonly TestClock _clock = new();
    private readonly RecordingEmailSender _mail = new();
    private readonly CustomerVerificationTokenGenerator _generator = new();

    private LogisticsDbContext Db()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LOGISTICS_TEST_DATABASE"));
        if (settings.Database is null || !settings.Database.StartsWith("test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Customer tests require a dedicated test_* database. Never use logistics_dev.");
        return new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(settings.ConnectionString).Options);
    }

    private CustomerService Service(LogisticsDbContext db) => new(db, _generator,
        Options.Create(new CustomerEmailVerificationOptions
        {
            TokenLifetimeHours = 24, VerificationUrl = "https://verification.example.invalid/customer/verify-email"
        }), _clock, _mail);

    private static CreateCustomerRequest NewCustomer(string? email = null, string? name = null) => new()
    {
        CustomerName = name ?? "LOG-20 test", CustomerType = "INDIVIDUAL", Phone = "0901234567",
        Email = email ?? $"log20-{Guid.NewGuid():N}@example.invalid"
    };

    private static UpdateCustomerRequest Update(CustomerResponse c, string? email = null, bool? active = null,
        string? name = null, long? version = null) => new()
    {
        CustomerName = name ?? c.CustomerName, CustomerType = c.CustomerType, TaxCode = c.TaxCode,
        Phone = c.Phone, Email = email ?? c.Email, RowVersion = version ?? c.RowVersion, IsActive = active
    };

    private async Task<CustomerResponse> Create(string? email = null, string? name = null)
    {
        await using var db = Db();
        return await Service(db).CreateAsync(NewCustomer(email, name));
    }

    private async Task<CustomerResponse> Read(long id)
    {
        await using var db = Db();
        return await Service(db).GetByIdAsync(id);
    }

    private async Task<CustomerResponse> Edit(CustomerResponse c, string? email = null, bool? active = null,
        string? name = null, long? version = null)
    {
        await using var db = Db();
        return await Service(db).UpdateAsync(c.Id, Update(c, email, active, name, version));
    }

    private async Task<string> Send(long id)
    {
        await using var db = Db();
        await Service(db).SendVerificationEmailAsync(id);
        return WebUtility.HtmlDecode(Regex.Match(_mail.Messages.Last().Body,
            @"token=([A-Za-z0-9_-]{43})").Groups[1].Value);
    }

    private async Task<CustomerEmailVerificationResult> Process(string token, string decision = "ACCEPT")
    {
        await using var db = Db();
        return await Service(db).ProcessEmailVerificationAsync(new() { Token = token, Decision = decision });
    }

    [PostgreSqlFact]
    public async Task CreateAndRead_NormalizesEmail_GeneratesCode_AndStartsUnverified()
    {
        var email = $"LOG20-{Guid.NewGuid():N}@EXAMPLE.INVALID";
        var c = await Create(" " + email + " ", "  Customer test  ");
        Assert.Matches("^CUS[0-9]{6}$", c.CustomerCode);
        Assert.Equal(email.ToLowerInvariant(), c.Email);
        Assert.Equal("Customer test", c.CustomerName);
        Assert.True(c.IsActive);
        Assert.False(c.IsEmailVerified);
        Assert.Equal(c, await Read(c.Id));
        await using var db = Db();
        Assert.Contains(await Service(db).GetListAsync(), item => item.Id == c.Id);
    }

    [PostgreSqlFact]
    public async Task ConcurrentCreates_ReceiveDifferentCodes()
    {
        var customers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Create()));
        Assert.Equal(8, customers.Select(c => c.CustomerCode).Distinct().Count());
        Assert.All(customers, c => Assert.Matches("^CUS[0-9]{6}$", c.CustomerCode));
    }

    [PostgreSqlFact]
    public async Task DuplicateEmails_AreRejectedOnCreateAndUpdate_IgnoringCase()
    {
        var first = await Create();
        await Assert.ThrowsAsync<ConflictException>(() => Create(first.Email.ToUpperInvariant()));
        var second = await Create();
        await Assert.ThrowsAsync<ConflictException>(() => Edit(second, email: first.Email.ToUpperInvariant()));
        Assert.Equal(second.Email, (await Read(second.Id)).Email);
    }

    [PostgreSqlFact]
    public async Task Update_PreservesCode_IncrementsVersion_RejectsStaleVersion()
    {
        var original = await Create();
        var changed = await Edit(original, name: "Changed customer");
        Assert.Equal(original.CustomerCode, changed.CustomerCode);
        Assert.Equal(original.RowVersion + 1, changed.RowVersion);
        await Assert.ThrowsAsync<ConflictException>(() => Edit(original, name: "Stale update"));
        Assert.Equal("Changed customer", (await Read(original.Id)).CustomerName);
    }

    [PostgreSqlFact]
    public async Task Activity_CanStopAndReactivate_WithoutLosingEmailVerification()
    {
        var c = await Create();
        await Process(await Send(c.Id));
        c = await Read(c.Id);
        var stopped = await Edit(c, active: false);
        Assert.False(stopped.IsActive);
        Assert.Equal(c.EmailVerifiedAt, stopped.EmailVerifiedAt);
        var unchanged = await Edit(stopped, name: "Still inactive");
        Assert.False(unchanged.IsActive); // omitted IsActive must not reactivate
        var active = await Edit(unchanged, active: true);
        Assert.True(active.IsActive);
        Assert.Equal(c.CustomerCode, active.CustomerCode);
        Assert.Equal(c.EmailVerifiedAt, active.EmailVerifiedAt);
    }

    [PostgreSqlFact]
    public async Task Delete_IsSoft_AndRejectsStaleVersion()
    {
        var c = await Create();
        var changed = await Edit(c, name: "Before deactivate");
        await using (var db = Db())
            await Assert.ThrowsAsync<ConflictException>(() => Service(db).DeactivateAsync(c.Id, c.RowVersion));
        await using (var db = Db())
            await Service(db).DeactivateAsync(c.Id, changed.RowVersion);
        var stored = await Read(c.Id);
        Assert.False(stored.IsActive);
        Assert.Equal(c.CustomerCode, stored.CustomerCode);
    }

    [PostgreSqlFact]
    public async Task EmailContainsBothDecisions_StoresOnlyHash_AndExpiresIn24Hours()
    {
        var c = await Create(name: "Customer <script>alert(1)</script>");
        var raw = await Send(c.Id);
        var mail = Assert.Single(_mail.Messages);
        Assert.Equal(c.Email, mail.To);
        Assert.Contains("decision=ACCEPT", mail.Body);
        Assert.Contains("decision=REJECT", mail.Body);
        Assert.Contains("https://verification.example.invalid/customer/verify-email", mail.Body);
        Assert.DoesNotContain("<script>", mail.Body);
        await using var db = Db();
        var token = await db.CustomerEmailVerificationTokens.SingleAsync(t => t.CustomerId == c.Id);
        Assert.Equal(_generator.ComputeHash(raw), token.TokenHash);
        Assert.NotEqual(raw, token.TokenHash);
        Assert.Equal(TimeSpan.FromHours(24), token.ExpiresAt - token.CreatedAt);
    }

    [PostgreSqlFact]
    public async Task Accept_VerifiesCustomer_AndTokenCannotBeUsedTwice()
    {
        var c = await Create();
        var token = await Send(c.Id);
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(token));
        var verified = await Read(c.Id);
        Assert.True(verified.IsEmailVerified);
        Assert.Equal(_clock.GetUtcNow(), verified.EmailVerifiedAt);
        Assert.Equal(CustomerEmailVerificationResult.AlreadyUsed, await Process(token));
        Assert.Equal(verified.EmailVerifiedAt, (await Read(c.Id)).EmailVerifiedAt);
        await using var db = Db();
        Assert.NotNull((await db.CustomerEmailVerificationTokens.SingleAsync(t => t.CustomerId == c.Id)).UsedAt);
    }

    [PostgreSqlFact]
    public async Task ConcurrentAccepts_OnlyOneCanVerify()
    {
        var c = await Create();
        var token = await Send(c.Id);
        var results = await Task.WhenAll(Process(token), Process(token));
        Assert.Equal(1, results.Count(r => r == CustomerEmailVerificationResult.Verified));
        Assert.Equal(1, results.Count(r => r == CustomerEmailVerificationResult.AlreadyUsed));
    }

    [PostgreSqlFact]
    public async Task Reject_InvalidatesToken_DoesNotDeactivate_AndAllowsResend()
    {
        var c = await Create();
        var token = await Send(c.Id);
        Assert.Equal(CustomerEmailVerificationResult.Declined, await Process(token, "REJECT"));
        Assert.Equal(CustomerEmailVerificationResult.InvalidToken, await Process(token));
        var stored = await Read(c.Id);
        Assert.True(stored.IsActive);
        Assert.False(stored.IsEmailVerified);
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(await Send(c.Id)));
    }

    [PostgreSqlFact]
    public async Task Resend_InvalidatesOldToken_AndNewTokenWorks()
    {
        var c = await Create();
        var oldToken = await Send(c.Id);
        var newToken = await Send(c.Id);
        Assert.NotEqual(oldToken, newToken);
        Assert.Equal(CustomerEmailVerificationResult.InvalidToken, await Process(oldToken));
        await using (var db = Db())
            Assert.Equal(1, await db.CustomerEmailVerificationTokens.CountAsync(t => t.CustomerId == c.Id
                && t.UsedAt == null && t.InvalidatedAt == null));
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(newToken));
    }

    [PostgreSqlFact]
    public async Task ExpiredToken_IsRejectedAtExactBoundary_AndResendWorks()
    {
        var c = await Create();
        var token = await Send(c.Id);
        _clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(CustomerEmailVerificationResult.ExpiredToken, await Process(token));
        Assert.False((await Read(c.Id)).IsEmailVerified);
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(await Send(c.Id)));
    }

    [PostgreSqlFact]
    public async Task UnknownToken_AndInvalidDecision_DoNotVerify()
    {
        Assert.Equal(CustomerEmailVerificationResult.InvalidToken, await Process(new string('A', 43)));
        await Assert.ThrowsAsync<BadRequestException>(() => Process(new string('A', 43), "OTHER"));
    }

    [PostgreSqlFact]
    public async Task EmailChange_ClearsVerification_InvalidatesTokensEvenWhenChangingBack()
    {
        var c = await Create();
        var token = await Send(c.Id);
        var other = await Edit(c, email: $"changed-{Guid.NewGuid():N}@example.invalid");
        await Edit(other, email: c.Email);
        Assert.Equal(CustomerEmailVerificationResult.InvalidToken, await Process(token));
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(await Send(c.Id)));
        var verified = await Read(c.Id);
        var changed = await Edit(verified, email: $"again-{Guid.NewGuid():N}@example.invalid");
        Assert.False(changed.IsEmailVerified);
        Assert.Null(changed.EmailVerifiedAt);
    }

    [PostgreSqlFact]
    public async Task InactiveCustomer_CannotSendOrVerify_AndVerifiedCustomerCannotResend()
    {
        var c = await Create();
        var token = await Send(c.Id);
        c = await Edit(c, active: false);
        await Assert.ThrowsAsync<BadRequestException>(() => Send(c.Id));
        Assert.Equal(CustomerEmailVerificationResult.CustomerInactive, await Process(token));
        c = await Edit(c, active: true);
        await Process(token);
        await Assert.ThrowsAsync<ConflictException>(() => Send(c.Id));
    }

    [PostgreSqlFact]
    public async Task ServiceEligibility_RejectsMissingInactiveAndUnverifiedCustomers()
    {
        await using var db = Db();
        var service = Service(db);
        await Assert.ThrowsAsync<NotFoundException>(() => service.EnsureEligibleForRequestAsync(long.MaxValue));
        var c = await Create();
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(c.Id));
        await Process(await Send(c.Id));
        await service.EnsureEligibleForRequestAsync(c.Id);
        await Edit(await Read(c.Id), active: false);
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(c.Id));
    }

    [PostgreSqlFact]
    public async Task DatabaseTrigger_BlocksDraftForUnverifiedAndInactive_AllowsVerified()
    {
        var c = await Create();
        await Assert.ThrowsAsync<DbUpdateException>(() => InsertDraft(c.Id));
        await Process(await Send(c.Id));
        await InsertDraft(c.Id);
        await Edit(await Read(c.Id), active: false);
        await Assert.ThrowsAsync<DbUpdateException>(() => InsertDraft(c.Id));
    }

    private async Task InsertDraft(long customerId)
    {
        await using var db = Db();
        db.TransportRequests.Add(new TransportRequest
        {
            CustomerId = customerId, RequestCode = "TST" + Guid.NewGuid().ToString("N")[..20],
            SourceType = TransportRequestSourceType.Manual
        });
        await db.SaveChangesAsync();
    }

    [PostgreSqlFact]
    public async Task CreateController_AutomaticallySendsVerificationEmail()
    {
        await using var db = Db();
        var controller = new CustomersController(Service(db), NullLogger<CustomersController>.Instance);
        var action = await controller.Create(NewCustomer(), default);
        var created = Assert.IsType<CreatedAtActionResult>(action.Result);
        var result = Assert.IsType<CreateCustomerResponse>(created.Value);
        Assert.Equal(201, created.StatusCode);
        Assert.True(result.VerificationEmailSent);
        Assert.False(result.Customer.IsEmailVerified);
        Assert.Single(_mail.Messages);
    }

    [PostgreSqlFact]
    public async Task SmtpFailure_KeepsCreatedCustomer_AndReportsEmailNotSent()
    {
        _mail.Fail = true;
        await using var db = Db();
        var controller = new CustomersController(Service(db), NullLogger<CustomersController>.Instance);
        var action = await controller.Create(NewCustomer(), default);
        var created = Assert.IsType<CreatedAtActionResult>(action.Result);
        var result = Assert.IsType<CreateCustomerResponse>(created.Value);
        Assert.False(result.VerificationEmailSent);
        Assert.False((await Read(result.Customer.Id)).IsEmailVerified);
        _mail.Fail = false;
        Assert.Equal(CustomerEmailVerificationResult.Verified, await Process(await Send(result.Customer.Id)));
    }

    private sealed class TestClock : TimeProvider
    {
        // PostgreSQL timestamptz stores microseconds (10 .NET ticks).
        private DateTimeOffset _now = new(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<(string To, string Body)> Messages { get; } = [];
        public bool Fail { get; set; }
        public Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new IOException("Simulated SMTP failure; no real email is sent.");
            Messages.Add((recipientEmail, htmlBody));
            return Task.CompletedTask;
        }
    }
}

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class CustomerPhonePostgreSqlTests
{
 private sealed class NoMail:IEmailSender
 {public Task SendAsync(string recipientEmail,string subject,string htmlBody,CancellationToken cancellationToken=default)=>throw new InvalidOperationException("No SMTP permitted.");}
 [DbUpFact]public async Task Legacy_phone_survives_other_edits_but_changed_phone_must_validate_before_any_write()
 {
  using var owned=new DatabaseMigrationTests.OwnedDatabase("test_log25_");owned.Run(new MigrationCatalog(),MigrationOperation.Bootstrap);
  await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options);
  var service=new CustomerService(db,new CustomerVerificationTokenGenerator(),Options.Create(new CustomerEmailVerificationOptions()),TimeProvider.System,new NoMail());
  await Assert.ThrowsAsync<ValidationException>(()=>service.CreateAsync(new(){CustomerName="No partial write",CustomerType="INDIVIDUAL",Phone="bad",Email="bad@example.invalid"}));
  Assert.Empty(await db.Customers.ToArrayAsync());
  var c=await service.CreateAsync(new(){CustomerName="Synthetic customer",CustomerType="INDIVIDUAL",Phone=" 0909998888 ",Email="synthetic@example.invalid"});
  Assert.Equal("0909998888",c.Phone);
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET phone='+84901234567' WHERE customer_id={c.Id}");db.ChangeTracker.Clear();
  c=await service.GetByIdAsync(c.Id);Assert.Equal("+84901234567",c.Phone);
  UpdateCustomerRequest Input(string phone,string name)=>new(){CustomerName=name,CustomerType=c.CustomerType,Phone=phone,TaxCode=c.TaxCode,Email=c.Email,RowVersion=c.RowVersion};
  c=await service.UpdateAsync(c.Id,Input(c.Phone,"Other field changed"));Assert.Equal("+84901234567",c.Phone);
  Assert.Contains(await service.GetListAsync(),row=>row.Id==c.Id&&row.Phone==c.Phone);
  var token=new CustomerVerificationTokenGenerator().Generate();var now=DateTimeOffset.UtcNow;
  db.CustomerEmailVerificationTokens.Add(new(){CustomerId=c.Id,Email=c.Email,TokenHash=token.TokenHash,CreatedAt=now,ExpiresAt=now.AddHours(1)});await db.SaveChangesAsync();db.ChangeTracker.Clear();
  Assert.Equal(CustomerEmailVerificationResult.Verified,await service.ProcessEmailVerificationAsync(new(){Token=token.Token,Decision="ACCEPT"}));db.ChangeTracker.Clear();
  c=await service.GetByIdAsync(c.Id);Assert.Equal("+84901234567",c.Phone);
  await service.DeactivateAsync(c.Id,c.RowVersion);db.ChangeTracker.Clear();c=await service.GetByIdAsync(c.Id);Assert.False(c.IsActive);Assert.Equal("+84901234567",c.Phone);
  await Assert.ThrowsAsync<ValidationException>(()=>service.UpdateAsync(c.Id,Input("+85901234567","Must not persist")));db.ChangeTracker.Clear();
  var after=await service.GetByIdAsync(c.Id);Assert.Equal(c.CustomerName,after.CustomerName);Assert.Equal(c.RowVersion,after.RowVersion);
  c=await service.UpdateAsync(c.Id,Input(" 0909998888 ",c.CustomerName));Assert.Equal("0909998888",c.Phone);
 }
}
