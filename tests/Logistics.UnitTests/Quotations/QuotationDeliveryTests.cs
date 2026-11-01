using Logistics.Application.Abstractions.Email;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Infrastructure.Quotations;
using MailKit.Net.Smtp;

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
    public void Approved_migration_keeps_log20_schema_and_has_fencing_indexes_and_no_transaction_wrapper()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        Assert.Contains("claim_generation", sql); Assert.Contains("uq_quote_email_active", sql);
        Assert.Contains("REFERENCES public.idempotency_requests", sql);
        Assert.DoesNotContain("ALTER TABLE public.email_action_tokens", sql);
        Assert.DoesNotContain("ALTER TABLE public.email_delivery_logs", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(BEGIN|COMMIT)\s*;", sql);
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
