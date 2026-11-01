using Logistics.Api.Quotations;
using Logistics.Application.Quotations;
using Logistics.Infrastructure.Email;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Quotations;

[Collection(PostgreSqlCollection.Name)]
public sealed class QuotationConfigurationPostgreSqlTests
{
    private static void DeleteOwned(string directory)
    {
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("log25-config-", Path.GetFileName(directory));
        Directory.Delete(directory, true);
    }
    private static IOptions<QuotationDeliveryOptions> Settings(string mode, string directory) => Options.Create(new QuotationDeliveryOptions
    {
        Enabled = mode != "disabled", PublicBaseUrl = mode == "bad-url" ? "http://example.invalid" : "https://example.invalid",
        KeyRingPath = mode == "bad-keyring" ? "relative-keyring" : directory
    });
    private static QuotationPayloadProtector Protection(IOptions<QuotationDeliveryOptions> options, string mode) => new(options,
        Options.Create(mode == "bad-smtp" ? new SmtpOptions() : new SmtpOptions
        { Host = "smtp.example.invalid", Username = "synthetic", Password = "synthetic-test-only", FromEmail = "test@example.invalid" }));

    [Log25PostgreSqlWriteFact]
    public async Task Unready_publication_rolls_back_quote_version_and_command_without_token_or_job()
    {
        foreach (var mode in new[] { "disabled", "bad-url", "bad-keyring", "bad-smtp" })
        {
            var directory = Path.Combine(Path.GetTempPath(), "log25-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var fixture = await QuotationPostgreSqlFixture.Create(); var draft = await fixture.CreateDraft();
                var key = Guid.NewGuid().ToString("N"); var options = Settings(mode, directory);
                await using (var db = await fixture.Db())
                {
                    var service = new QuotationDispatchService(db, new QuotationCommandRunner(db, fixture.Time), new QuotationReadService(db),
                        Protection(options, mode), options, fixture.Time);
                    await Assert.ThrowsAsync<QuotationDeliveryUnavailableException>(() => service.DispatchAsync(fixture.Actor, draft.Quotation.Id, key,
                        new() { RowVersion = draft.Quotation.RowVersion }, false, default));
                }
                await using var check = await fixture.Db();
                var after = await new QuotationReadService(check).GetByIdAsync(draft.Quotation.Id);
                Assert.Equal(draft.Quotation.Status, after.Quotation.Status);
                Assert.Equal(draft.Quotation.RowVersion, after.Quotation.RowVersion);
                Assert.Equal(draft.Quotation.TotalAmount, after.Quotation.TotalAmount);
                Assert.False(await check.QuotationEmailOutbox.AnyAsync(j => j.QuotationId == draft.Quotation.Id));
                Assert.False(await check.EmailActionTokens.AnyAsync(t => t.RelatedEntityId == draft.Quotation.Id && t.Scope == Logistics.Domain.Enums.EmailActionScope.Quotation));
                Assert.False(await check.IdempotencyRequests.AnyAsync(c => c.AccountId == fixture.Actor && c.IdempotencyKey == key));
            }
            finally { DeleteOwned(directory); }
        }
    }

    [Log25PostgreSqlWriteFact]
    public async Task Unready_worker_leaves_pending_job_and_attempt_history_unchanged()
    {
        var fixture = await QuotationPostgreSqlFixture.Create(); var draft = await fixture.CreateDraft(); await fixture.Publish(draft);
        var directory = Path.Combine(Path.GetTempPath(), "log25-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var mode in new[] { "disabled", "bad-url", "bad-keyring", "bad-smtp" })
            {
                var options = Settings(mode, directory); var sender = new QuotationPostgreSqlFixture.FakeSender();
                await using (var db = await fixture.Db())
                {
                    var worker = new QuotationOutboxProcessor(db, Protection(options, mode), sender, options, fixture.Time);
                    if (mode == "disabled") Assert.False(await worker.ProcessNextAsync(default));
                    else await Assert.ThrowsAsync<QuotationDeliveryUnavailableException>(() => worker.ProcessNextAsync(default));
                }
                await using var check = await fixture.Db();
                var job = await check.QuotationEmailOutbox.SingleAsync(j => j.QuotationId == draft.Quotation.Id);
                Assert.Equal("PENDING", job.State); Assert.Equal(0, job.AttemptCount); Assert.Equal(0, job.ClaimGeneration);
                Assert.Null(job.ClaimedBy); Assert.Null(job.LeaseUntil); Assert.Null(job.CompletedAt);
                Assert.False(await check.QuotationEmailAttempts.AnyAsync(a => a.OutboxId == job.Id));
                Assert.Equal(0, sender.Calls);
            }
        }
        finally { DeleteOwned(directory); }
    }
}
