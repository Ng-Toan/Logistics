using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Infrastructure.Email;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Data;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationDeliveryTests
{
    private sealed class Sender(Func<CancellationToken, Task> send) : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string email, string subject, string html, CancellationToken ct = default)
        { Calls++; return send(ct); }
    }
    private static readonly QuotationEmailPayload Payload = new("test@example.invalid", "subject", "body", "test-only");
    [Fact]
    public async Task Success_is_sent_but_disconnect_failure_or_timeout_is_unknown_without_retry()
    {
        var sender = new Sender(_ => Task.CompletedTask);
        Assert.Equal("SENT", (await QuotationSmtpAttempt.SendAsync(sender, Payload, default)).State);
        foreach (var error in new Exception[] { new IOException("disconnect-after-accept"), new OperationCanceledException(), new TimeoutException() })
        {
            sender = new Sender(_ => throw error);
            var result = await QuotationSmtpAttempt.SendAsync(sender, Payload, default);
            Assert.Equal("UNKNOWN", result.State); Assert.Equal("SMTP_OUTCOME_UNKNOWN", result.ErrorCode); Assert.Equal(1, sender.Calls);
        }
    }
    [Fact]
    public async Task Explicit_smtp_rejection_is_failed_not_unknown()
    {
        var sender = new Sender(_ => throw new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "test rejection"));
        Assert.Equal("FAILED", (await QuotationSmtpAttempt.SendAsync(sender, Payload, default)).State);
        Assert.Equal(1, sender.Calls);
    }
    [Fact]
    public void Expired_replay_never_authorizes_reexecution_and_changed_payload_is_conflict()
    {
        var now = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        Assert.Equal(QuotationReplayDecision.Replay, QuotationIdempotencyRules.Evaluate("same", "same", true, now.AddDays(1), true, now));
        Assert.Equal(QuotationReplayDecision.Expired, QuotationIdempotencyRules.Evaluate("same", "same", true, now, true, now));
        Assert.Equal(QuotationReplayDecision.Expired, QuotationIdempotencyRules.Evaluate("same", "same", true, now.AddDays(1), false, now));
        Assert.Equal(QuotationReplayDecision.Conflict, QuotationIdempotencyRules.Evaluate("old", "new", true, now, true, now));
        Assert.Equal(QuotationReplayDecision.Processing, QuotationIdempotencyRules.Evaluate("same", "same", false, now, false, now));
    }
    [Fact]
    public void Command_hash_includes_version_and_does_not_include_random_command_key()
    {
        var a = new QuotationDispatchRequest { RowVersion = 1 };
        Assert.Equal(QuotationCommandRunner.PayloadHash(a), QuotationCommandRunner.PayloadHash(new QuotationDispatchRequest { RowVersion = 1 }));
        Assert.NotEqual(QuotationCommandRunner.PayloadHash(a), QuotationCommandRunner.PayloadHash(new QuotationDispatchRequest { RowVersion = 2 }));
    }
    [Fact]
    public void Hash_normalizes_decimal_scale_property_order_and_timestamp_offset_but_not_description()
    {
        var first = new { Quantity = 1.00m, Description = "2030-01-01", ValidUntil = DateTimeOffset.Parse("2030-01-01T07:00:00+07:00") };
        var same = new { ValidUntil = DateTimeOffset.Parse("2030-01-01T00:00:00Z"), Description = "2030-01-01", Quantity = 1m };
        Assert.Equal(QuotationCommandRunner.PayloadHash(first), QuotationCommandRunner.PayloadHash(same));
        Assert.NotEqual(QuotationCommandRunner.PayloadHash(first), QuotationCommandRunner.PayloadHash(new { Quantity = 1m, Description = "2030-01-01Z", first.ValidUntil }));
    }
    [Fact]
    public void Options_fail_closed_for_missing_setup_bad_url_or_lease_shorter_than_timeout()
    {
        var options = new QuotationDeliveryOptions(); Assert.False(options.IsValid);
        options.Enabled = true; options.PublicBaseUrl = "https://example.invalid"; options.KeyRingPath = "test-only-not-opened";
        Assert.True(options.IsValid);
        options.OnlyQuotationNumber = "QUO-000005"; Assert.False(options.IsValid);
        options.OnlyRecipient = "buitu7098@example.invalid"; Assert.True(options.IsValid);
        options.OnlyQuotationNumber = "*"; Assert.False(options.IsValid);
        options.OnlyQuotationNumber = "QUO-000005"; options.OnlyRecipient = "not-an-address"; Assert.False(options.IsValid);
        options.OnlyQuotationNumber = ""; options.OnlyRecipient = ""; Assert.True(options.IsValid);
        options.LeaseSeconds = 60; Assert.False(options.IsValid);
        options.LeaseSeconds = 120; options.PublicBaseUrl = "http://example.invalid"; Assert.False(options.IsValid);
        options.PublicBaseUrl = "https://example.invalid"; options.SmtpTimeoutSeconds = int.MaxValue;
        Assert.False(options.IsValid);
    }
    [Fact]
    public void Lease_boundary_old_owner_and_old_generation_cannot_complete_delivery()
    {
        var now = DateTimeOffset.Parse("2030-01-01T00:00:00Z"); var owner = Guid.NewGuid();
        var job = new Logistics.Domain.Entities.QuotationEmailOutbox { State = "PROCESSING", ClaimedBy = owner,
            ClaimGeneration = 2, LeaseUntil = now.AddMinutes(2) };
        Assert.True(QuotationClaimRules.Owns(job, owner, 2, now));
        Assert.False(QuotationClaimRules.Owns(job, owner, 1, now));
        Assert.False(QuotationClaimRules.Owns(job, Guid.NewGuid(), 2, now));
        Assert.False(QuotationClaimRules.Owns(job, owner, 2, now.AddMinutes(2)));
        job.State = "UNKNOWN"; Assert.False(QuotationClaimRules.Owns(job, owner, 2, now));
    }
    [Fact]
    public void Business_failure_preserves_error_fields_but_temporary_setup_failure_is_not_cached()
    {
        var error = new Logistics.Application.Common.Exceptions.ValidationException(new Dictionary<string, string[]> { ["ValidUntil"] = ["Expired"] });
        var failure = QuotationCommandFailure.From(error)!;
        Assert.Equal(400, failure.Status);
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var stored = System.Text.Json.JsonSerializer.SerializeToDocument(failure, json);
        var decoded = System.Text.Json.JsonSerializer.Deserialize<QuotationCommandFailure>(stored.RootElement, json)!;
        var restored = Assert.IsType<Logistics.Application.Common.Exceptions.ValidationException>(decoded.Restore());
        Assert.Equal("Expired", restored.Errors["ValidUntil"][0]);
        Assert.Null(QuotationCommandFailure.From(new QuotationDeliveryUnavailableException("setup missing")));
        Assert.Null(QuotationCommandFailure.From(new IOException("outcome unknown")));
    }
}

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

public sealed class SmtpConfigurationIsolationTests
{
    private sealed class InvalidOptions : IOptions<SmtpOptions>
    {
        public int Reads;
        public SmtpOptions Value
        {
            get { Reads++; throw new OptionsValidationException("", typeof(SmtpOptions), ["Synthetic missing SMTP configuration"]); }
        }
    }
    [Fact]
    public async Task Invalid_smtp_does_not_break_service_resolution_but_is_validated_before_transport()
    {
        var options = new InvalidOptions();
        var sender = new SmtpEmailSender(options);
        Assert.Equal(0, options.Reads);
        await Assert.ThrowsAsync<OptionsValidationException>(() => sender.SendAsync("test@example.invalid", "synthetic", "synthetic"));
        Assert.Equal(1, options.Reads);
    }
}
