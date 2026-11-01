using System.Data;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationOutboxDisabledTests
{
    private sealed class NoProtection : IQuotationPayloadProtector
    {
        public void EnsureReady() => throw new InvalidOperationException("Must not use keyring");
        public string Protect(string value) => throw new InvalidOperationException();
        public string Unprotect(string value) => throw new InvalidOperationException();
    }
    private sealed class NoSender : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string email, string subject, string html, CancellationToken ct = default)
        { Calls++; throw new InvalidOperationException("Must not send email"); }
    }
    private sealed class UnavailableProtection : IQuotationPayloadProtector
    {
        public void EnsureReady() => throw new QuotationDeliveryUnavailableException("Synthetic keyring unavailable");
        public string Protect(string value) => throw new InvalidOperationException("Must not protect");
        public string Unprotect(string value) => throw new InvalidOperationException("Must not unprotect");
    }
    private static LogisticsDbContext Db() => new(new DbContextOptionsBuilder<LogisticsDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=never_open;Username=unused").Options);

    [Fact]
    public async Task Disabled_worker_never_connects_or_calls_transport_or_keyring()
    {
        await using var db = Db(); var sender = new NoSender();
        var processor = new QuotationOutboxProcessor(db, new NoProtection(), sender,
            Options.Create(new QuotationDeliveryOptions()), TimeProvider.System);
        Assert.False(await processor.ProcessNextAsync(default));
        Assert.Equal(0, sender.Calls); Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
    [Fact]
    public async Task Invalid_enabled_options_fail_before_claim_or_transport()
    {
        await using var db = Db(); var sender = new NoSender();
        var processor = new QuotationOutboxProcessor(db, new NoProtection(), sender,
            Options.Create(new QuotationDeliveryOptions { Enabled = true }), TimeProvider.System);
        await Assert.ThrowsAsync<QuotationDeliveryUnavailableException>(() => processor.ProcessNextAsync(default));
        Assert.Equal(0, sender.Calls); Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
    [Fact]
    public async Task Valid_options_but_unavailable_keyring_fail_before_expiry_claim_or_transport()
    {
        await using var db = Db(); var sender = new NoSender();
        var processor = new QuotationOutboxProcessor(db, new UnavailableProtection(), sender,
            Options.Create(new QuotationDeliveryOptions { Enabled = true, PublicBaseUrl = "https://example.invalid", KeyRingPath = "synthetic" }), TimeProvider.System);
        await Assert.ThrowsAsync<QuotationDeliveryUnavailableException>(() => processor.ProcessNextAsync(default));
        Assert.Equal(0, sender.Calls);
        Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task Missing_command_key_is_rejected_before_any_database_work()
    {
        await using var db = Db(); var invoked = false;
        await Assert.ThrowsAsync<BadRequestException>(() => new QuotationCommandRunner(db, TimeProvider.System)
            .RunAsync(1, "POST", "/api/quotations", null, new { }, _ => { invoked = true; return Task.FromResult(1); }, default));
        Assert.False(invoked); Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
}
