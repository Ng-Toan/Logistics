using Logistics.Api.Quotations;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Email;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Quotations;

// Written/compiled only in the current task. Do NOT select these tests without explicit
// permission and separately provisioned DB. No fixture applies SQL schema or sends SMTP.
[Collection(PostgreSqlCollection.Name)]
public sealed class QuotationPostgreSqlWorkflowTests
{
    [Log25PostgreSqlWriteFact]
    public async Task Publication_lock_timeout_is_conflict_without_enqueuing_or_changing_quote()
    {
        var f=await QuotationPostgreSqlFixture.Create();var draft=await f.CreateDraft();
        await using(var holder=await f.Db())
        await using(var transaction=await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={f.RequestId} FOR UPDATE");
            await Assert.ThrowsAsync<ConflictException>(()=>f.Publish(draft));
            await transaction.RollbackAsync();
        }
        await using var check=await f.Db();
        Assert.Equal(QuotationStatus.Draft,(await check.Quotations.SingleAsync(q=>q.Id==draft.Quotation.Id)).Status);
        Assert.False(await check.QuotationEmailOutbox.AnyAsync(o=>o.QuotationId==draft.Quotation.Id));
        Assert.False(await check.EmailActionTokens.AnyAsync(t=>t.RelatedEntityId==draft.Quotation.Id&&t.Scope==EmailActionScope.Quotation));
    }
    [Log25PostgreSqlWriteFact]
    public async Task Public_reply_lock_timeout_is_conflict_without_recording_response()
    {
        var f=await QuotationPostgreSqlFixture.Create();var draft=await f.CreateDraft();await f.Publish(draft);var token=await f.Token(draft.Quotation.Id);
        await using(var holder=await f.Db())
        await using(var transaction=await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={f.RequestId} FOR UPDATE");
            await using var contender=await f.Db();
            Assert.Equal(QuotationPublicReplyResult.Conflict,await new QuotationPublicReplyService(contender,f.Time).ReplyAsync(token,new(){Decision="ACCEPTED"},default));
            await transaction.RollbackAsync();
        }
        await using var check=await f.Db();
        Assert.Equal(QuotationStatus.Sent,(await check.Quotations.SingleAsync(q=>q.Id==draft.Quotation.Id)).Status);
        Assert.False(await check.QuotationResponses.AnyAsync(r=>r.QuotationId==draft.Quotation.Id));
        Assert.Null((await check.EmailActionTokens.SingleAsync(t=>t.RelatedEntityId==draft.Quotation.Id&&t.Scope==EmailActionScope.Quotation)).UsedAt);
    }
    [Log25PostgreSqlWriteFact]
    public async Task Fractional_quantities_round_each_line_to_vnd_and_match_database_check()
    {
        var f = await QuotationPostgreSqlFixture.Create();
        var input = new CreateQuotationDraftRequest { RequestId = f.RequestId, Items = [
            new() { ClientKey=Guid.NewGuid(), SequenceNumber=1, ChargeType="ADJUSTMENT", Description="Midpoint", Quantity=.125m, UnitPrice=100m },
            new() { ClientKey=Guid.NewGuid(), SequenceNumber=2, ChargeType="ADJUSTMENT", Description="Half VND", Quantity=.5m, UnitPrice=1m }] };
        var created = await f.CreateDraft(input);
        Assert.Equal(14m, created.Quotation.TotalAmount);
        await using var db = await f.Db();
        Assert.Equal(new[] { 13m, 1m }, await db.QuotationChargeItems.Where(l=>l.QuotationId==created.Quotation.Id)
            .OrderBy(l=>l.SequenceNumber).Select(l=>l.Amount).ToArrayAsync());
    }
    [Log25PostgreSqlWriteFact]
    public async Task Draft_roundtrip_replay_changed_payload_and_stale_update_are_protected()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var input = f.Input(); var key = Guid.NewGuid().ToString("N");
        var created = await f.CreateDraft(input, key); var replay = await f.CreateDraft(input, key);
        Assert.Equal(created.Quotation.Id, replay.Quotation.Id); Assert.Equal(100m, created.Quotation.TotalAmount);
        Assert.Equal(f.Time.GetUtcNow().AddDays(7), created.Quotation.ValidUntil);
        await Assert.ThrowsAsync<ConflictException>(() => f.CreateDraft(f.Input(), key));
        var update = Update(created);
        await using (var db = await f.Db())
        {
            var saved = await new QuotationDraftService(db, new QuotationReadService(db), f.Time).UpdateAsync(created.Quotation.Id, update);
            Assert.Equal(created.Quotation.VersionNumber, saved.Quotation.VersionNumber);
            Assert.Equal(created.Items[0].Id, saved.Items[0].Id); Assert.Equal(20m, saved.Quotation.TotalAmount);
            Assert.True(saved.Quotation.RowVersion > created.Quotation.RowVersion);
        }
        await using var stale = await f.Db();
        await Assert.ThrowsAsync<ConflictException>(() => new QuotationDraftService(stale, new QuotationReadService(stale), f.Time).UpdateAsync(created.Quotation.Id, update));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Parallel_creation_allocates_unique_codes_and_versions_per_request()
    {
        var f = await QuotationPostgreSqlFixture.Create();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => f.CreateDraft()));
        Assert.Equal(6, results.Select(r => r.Quotation.QuotationNumber).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 6), results.Select(r => r.Quotation.VersionNumber).Order());
        Assert.All(results, r => Assert.Matches(@"\AQUO-[0-9]{6,}\z", r.Quotation.QuotationNumber));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Concurrent_same_create_key_commits_one_draft_and_replays_the_other()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var input = f.Input(); var key = Guid.NewGuid().ToString("N");
        var results = await Task.WhenAll(f.CreateDraft(input, key), f.CreateDraft(input, key));
        Assert.Equal(results[0].Quotation.Id, results[1].Quotation.Id);
        await using var db = await f.Db(); Assert.Equal(1, await db.Quotations.CountAsync(q => q.RequestId == f.RequestId));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Two_stale_writers_cannot_silently_overwrite_each_other()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); var input = Update(draft);
        async Task<bool> Save()
        {
            await using var db = await f.Db();
            try { await new QuotationDraftService(db, new QuotationReadService(db), f.Time).UpdateAsync(draft.Quotation.Id, input); return true; }
            catch (ConflictException) { return false; }
        }
        Assert.Equal(1, (await Task.WhenAll(Save(), Save())).Count(ok => ok));
    }

    private sealed class FailSecondRead(IQuotationReadService read, int failAt = 2) : IQuotationReadService
    {
        private int _calls;
        public Task<QuotationDetailResponse> GetByIdAsync(long id, CancellationToken ct = default)
            => ++_calls == failAt ? throw new InvalidOperationException("Injected before commit") : read.GetByIdAsync(id, ct);
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery q, CancellationToken ct = default) => read.GetPageAsync(q, ct);
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? q, int page, CancellationToken ct = default) => read.GetEligibleRequestsAsync(q, page, ct);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Publication_failure_rolls_back_status_token_outbox_and_command_together()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); var key = Guid.NewGuid().ToString("N");
        await using (var db = await f.Db())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Dispatch(db, new FailSecondRead(new QuotationReadService(db)))
                .DispatchAsync(f.Actor, draft.Quotation.Id, key, new() { RowVersion = draft.Quotation.RowVersion }, false, default));
        await using var check = await f.Db(); var id = draft.Quotation.Id;
        Assert.Equal(QuotationStatus.Draft, (await check.Quotations.SingleAsync(q => q.Id == id)).Status);
        Assert.False(await check.EmailActionTokens.AnyAsync(t => t.Scope == EmailActionScope.Quotation && t.RelatedEntityId == id));
        Assert.False(await check.QuotationEmailOutbox.AnyAsync(o => o.QuotationId == id));
        Assert.False(await check.IdempotencyRequests.AnyAsync(c => c.AccountId == f.Actor && c.IdempotencyKey == key));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Draft_create_and_update_failure_roll_back_parent_children_version_and_command()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var input = f.Input(); var key = Guid.NewGuid().ToString("N");
        await using (var db = await f.Db())
            await Assert.ThrowsAsync<InvalidOperationException>(() => new QuotationCommandRunner(db, f.Time).RunAsync(f.Actor, "POST", "/api/quotations", key, input,
                _ => new QuotationDraftService(db, new FailSecondRead(new QuotationReadService(db), 1), f.Time).CreateAsync(input), default));
        await using (var check = await f.Db()) Assert.False(await check.Quotations.AnyAsync(q => q.RequestId == f.RequestId));
        var draft = await f.CreateDraft(); var update = Update(draft);
        await using (var db = await f.Db())
            await Assert.ThrowsAsync<InvalidOperationException>(() => new QuotationDraftService(db,
                new FailSecondRead(new QuotationReadService(db), 1), f.Time).UpdateAsync(draft.Quotation.Id, update));
        await using var reopened = await f.Db(); var detail = await new QuotationReadService(reopened).GetByIdAsync(draft.Quotation.Id);
        Assert.Equal(draft.Quotation.RowVersion, detail.Quotation.RowVersion); Assert.Equal(draft.Items[0].Quantity, detail.Items[0].Quantity);
        Assert.False(await reopened.IdempotencyRequests.AnyAsync(c => c.AccountId == f.Actor && c.IdempotencyKey == key));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Same_publication_key_replays_without_duplicate_token_or_outbox()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); var key = Guid.NewGuid().ToString("N");
        var first = await f.Publish(draft, key); var replay = await f.Publish(draft, key);
        Assert.Equal(first.Detail.Quotation.RowVersion, replay.Detail.Quotation.RowVersion);
        await using var check = await f.Db();
        Assert.Equal(1, await check.QuotationEmailOutbox.CountAsync(o => o.QuotationId == draft.Quotation.Id));
        Assert.Equal(1, await check.EmailActionTokens.CountAsync(t => t.Scope == EmailActionScope.Quotation && t.RelatedEntityId == draft.Quotation.Id));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Recorded_business_error_replays_without_mutation_and_changed_payload_conflicts()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(new CreateQuotationDraftRequest { RequestId = f.RequestId, Items = [] });
        var key = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<ValidationException>(() => f.Publish(draft, key));
        await Assert.ThrowsAsync<ValidationException>(() => f.Publish(draft, key));
        await using var check = await f.Db();
        var command = await check.IdempotencyRequests.SingleAsync(c => c.AccountId == f.Actor && c.IdempotencyKey == key);
        Assert.Equal(IdempotencyProcessingStatus.Failed, command.ProcessingStatus);
        Assert.False(await check.QuotationEmailOutbox.AnyAsync(o => o.QuotationId == draft.Quotation.Id));
        await Assert.ThrowsAsync<ConflictException>(() => f.Dispatch(check).DispatchAsync(f.Actor, draft.Quotation.Id, key,
            new() { RowVersion = draft.Quotation.RowVersion + 1 }, false, default));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Expired_command_cache_does_not_allow_create_again()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var input = f.Input(); var key = Guid.NewGuid().ToString("N");
        await f.CreateDraft(input, key);
        await using (var db = await f.Db())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.idempotency_requests SET expires_at={f.Time.GetUtcNow().AddDays(1)}, response_body=NULL WHERE account_id={f.Actor} AND idempotency_key={key}");
        f.Time.Advance(TimeSpan.FromDays(2));
        await Assert.ThrowsAsync<QuotationReplayExpiredException>(() => f.CreateDraft(input, key));
        await using var check = await f.Db(); Assert.Equal(1, await check.Quotations.CountAsync(q => q.RequestId == f.RequestId));
    }

    [Log25PostgreSqlWriteFact]
    public async Task New_draft_preserves_old_link_but_publishing_supersedes_it()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var old = await f.CreateDraft(); await f.Publish(old); var token = await f.Token(old.Quotation.Id);
        var next = await f.CreateDraft();
        await using (var db = await f.Db()) Assert.True((await new QuotationPublicReplyService(db, f.Time).ReadAsync(token, default))!.CanReply);
        await f.Publish(next);
        await using var check = await f.Db();
        Assert.Equal(QuotationPublicReplyResult.Unavailable, await new QuotationPublicReplyService(check, f.Time).ReplyAsync(token, new() { Decision = "ACCEPTED" }, default));
        Assert.Equal(QuotationStatus.Superseded, (await check.Quotations.AsNoTracking().SingleAsync(q => q.Id == old.Quotation.Id)).Status);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Concurrent_final_decisions_produce_one_result_and_same_decision_replays_after_expiry()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft); var token = await f.Token(draft.Quotation.Id);
        async Task<QuotationPublicReplyResult> Reply(string decision)
        {
            await using var db = await f.Db();
            return await new QuotationPublicReplyService(db, f.Time).ReplyAsync(token, new() { Decision = decision, Comment = "test reason" }, default);
        }
        var results = await Task.WhenAll(Reply("ACCEPTED"), Reply("REJECTED"));
        Assert.Equal(1, results.Count(r => r == QuotationPublicReplyResult.Recorded));
        Assert.Equal(1, results.Count(r => r == QuotationPublicReplyResult.Conflict));
        await using var check = await f.Db(); var previous = await check.QuotationResponses.SingleAsync(r => r.QuotationId == draft.Quotation.Id);
        Assert.Equal("" + (await check.EmailActionTokens.SingleAsync(t => t.RelatedEntityId == draft.Quotation.Id && t.Scope == EmailActionScope.Quotation)).RecipientEmail, previous.RespondedEmail);
        f.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal(QuotationPublicReplyResult.Replayed, await Reply(previous.ResponseType == CustomerResponseType.Accepted ? "ACCEPTED" : "REJECTED"));
    }

    [Log25PostgreSqlWriteFact]
    public async Task Publication_racing_old_acceptance_has_no_contradictory_outcome()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var old = await f.CreateDraft(); await f.Publish(old);
        var token = await f.Token(old.Quotation.Id); var next = await f.CreateDraft();
        async Task<bool> Publish()
        { try { await f.Publish(next); return true; } catch (ValidationException) { return false; } }
        async Task<QuotationPublicReplyResult> Reply()
        { await using var db = await f.Db(); return await new QuotationPublicReplyService(db, f.Time).ReplyAsync(token, new() { Decision = "ACCEPTED" }, default); }
        var publish = Publish(); var reply = Reply(); await Task.WhenAll(publish, (Task)reply);
        Assert.True(publish.Result ? reply.Result == QuotationPublicReplyResult.Unavailable : reply.Result == QuotationPublicReplyResult.Recorded);
        await using var check = await f.Db(); Assert.True(await check.Quotations.CountAsync(q => q.RequestId == f.RequestId && q.Status == QuotationStatus.Accepted) <= 1);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Worker_observes_committed_publication_and_sends_only_fake_email()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
        var sender = new QuotationPostgreSqlFixture.FakeSender(async () =>
        {
            await using var separate = await f.Db();
            Assert.Equal(QuotationStatus.Sent, (await separate.Quotations.SingleAsync(q => q.Id == draft.Quotation.Id)).Status);
            var job = await separate.QuotationEmailOutbox.SingleAsync(o => o.QuotationId == draft.Quotation.Id);
            Assert.Equal("PROCESSING", job.State);
            Assert.Equal(IdempotencyProcessingStatus.Completed, (await separate.IdempotencyRequests.SingleAsync(c => c.Id == job.CommandId)).ProcessingStatus);
        });
        await using (var db = await f.Db()) Assert.True(await f.Worker(db, sender).ProcessNextAsync(default));
        Assert.Equal(1, sender.Calls);
        await using var check = await f.Db(); Assert.Equal("SENT", (await check.QuotationEmailOutbox.SingleAsync(o => o.QuotationId == draft.Quotation.Id)).State);
        Assert.NotNull((await check.Quotations.SingleAsync(q => q.Id == draft.Quotation.Id)).SentAt);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Two_workers_claim_one_pending_job_only_once()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
        var sender = new QuotationPostgreSqlFixture.FakeSender();
        await using var one = await f.Db(); await using var two = await f.Db();
        var results = await Task.WhenAll(f.Worker(one, sender).ProcessNextAsync(default), f.Worker(two, sender).ProcessNextAsync(default));
        Assert.Equal(1, results.Count(r => r)); Assert.Equal(1, sender.Calls);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Smtp_rejection_is_failed_while_quotation_stays_published()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
        var sender = new QuotationPostgreSqlFixture.FakeSender(() => throw new MailKit.Net.Smtp.SmtpCommandException(
            MailKit.Net.Smtp.SmtpErrorCode.MessageNotAccepted, MailKit.Net.Smtp.SmtpStatusCode.TransactionFailed, "test rejection"));
        await using (var db = await f.Db()) Assert.True(await f.Worker(db, sender).ProcessNextAsync(default));
        await using var check = await f.Db();
        var job = await check.QuotationEmailOutbox.SingleAsync(o => o.QuotationId == draft.Quotation.Id);
        Assert.Equal("FAILED", job.State); Assert.Equal("SMTP_REJECTED", job.ErrorCode);
        Assert.Equal(QuotationStatus.Sent, (await check.Quotations.SingleAsync(q => q.Id == draft.Quotation.Id)).Status);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Expired_superseded_and_final_quotations_cannot_enqueue_resend()
    {
        foreach (var state in new[] { "expired", "superseded", "final" })
        {
            var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
            if (state == "expired") f.Time.Advance(TimeSpan.FromDays(8));
            else if (state == "superseded") await f.Publish(await f.CreateDraft());
            else
            {
                var token = await f.Token(draft.Quotation.Id); await using var replying = await f.Db();
                Assert.Equal(QuotationPublicReplyResult.Recorded, await new QuotationPublicReplyService(replying, f.Time)
                    .ReplyAsync(token, new() { Decision = "ACCEPTED" }, default));
            }
            await using var db = await f.Db(); var detail = await new QuotationReadService(db).GetByIdAsync(draft.Quotation.Id);
            await Assert.ThrowsAsync<ValidationException>(() => f.Dispatch(db).DispatchAsync(f.Actor, draft.Quotation.Id,
                Guid.NewGuid().ToString("N"), new() { RowVersion = detail.Quotation.RowVersion, ConfirmPossibleDuplicate = true }, true, default));
            Assert.Equal(1, await db.QuotationEmailOutbox.CountAsync(o => o.QuotationId == draft.Quotation.Id));
        }
    }

    [Log25PostgreSqlWriteFact]
    public async Task Unknown_has_no_auto_retry_and_resend_reuses_exact_payload_token_and_expiry()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
        var sender = new QuotationPostgreSqlFixture.FakeSender(() => throw new IOException("test unknown"));
        await using (var db = await f.Db()) Assert.True(await f.Worker(db, sender).ProcessNextAsync(default));
        await using (var db = await f.Db()) Assert.False(await f.Worker(db, sender).ProcessNextAsync(default));
        Assert.Equal(1, sender.Calls);
        await using (var db = await f.Db())
        {
            var detail = await new QuotationReadService(db).GetByIdAsync(draft.Quotation.Id);
            await Assert.ThrowsAsync<BadRequestException>(() => f.Dispatch(db).DispatchAsync(f.Actor, draft.Quotation.Id, Guid.NewGuid().ToString("N"),
                new() { RowVersion = detail.Quotation.RowVersion }, true, default));
        }
        await using (var db = await f.Db())
        {
            var detail = await new QuotationReadService(db).GetByIdAsync(draft.Quotation.Id);
            await f.Dispatch(db).DispatchAsync(f.Actor, draft.Quotation.Id, Guid.NewGuid().ToString("N"),
                new() { RowVersion = detail.Quotation.RowVersion, ConfirmPossibleDuplicate = true }, true, default);
        }
        await using var check = await f.Db(); var jobs = await check.QuotationEmailOutbox.Where(o => o.QuotationId == draft.Quotation.Id).OrderBy(o => o.Id).ToArrayAsync();
        Assert.Equal(2, jobs.Length); Assert.Equal(jobs[0].TokenId, jobs[1].TokenId); Assert.Equal(jobs[0].ProtectedPayload, jobs[1].ProtectedPayload);
        Assert.Equal(draft.Quotation.ValidUntil, (await check.Quotations.SingleAsync(q => q.Id == draft.Quotation.Id)).ValidUntil);
    }

    [Log25PostgreSqlWriteFact]
    public async Task Lease_expiry_fences_old_worker_without_resending_unknown()
    {
        var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft(); await f.Publish(draft);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new QuotationPostgreSqlFixture.FakeSender(async () => { entered.SetResult(); await release.Task; });
        await using var old = await f.Db(); var sending = f.Worker(old, sender).ProcessNextAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); f.Time.Advance(TimeSpan.FromSeconds(121));
        try { await using var other = await f.Db(); Assert.False(await f.Worker(other, sender).ProcessNextAsync(default)); }
        finally { release.TrySetResult(); }
        await sending;
        await using var check = await f.Db();
        Assert.Equal("UNKNOWN", (await check.QuotationEmailOutbox.SingleAsync(o => o.QuotationId == draft.Quotation.Id)).State);
        Assert.Null((await check.Quotations.SingleAsync(q => q.Id == draft.Quotation.Id)).SentAt); Assert.Equal(1, sender.Calls);
    }

    private static UpdateQuotationDraftRequest Update(QuotationDetailResponse draft) => new()
    {
        RequestId = draft.Quotation.RequestId, RowVersion = draft.Quotation.RowVersion, ValidUntil = draft.Quotation.ValidUntil,
        Items = [new() { Id = draft.Items[0].Id, ClientKey = Guid.NewGuid(), Description = "updated", SequenceNumber = 1,
            ChargeType = "ADJUSTMENT", Quantity = 2, UnitPrice = 10 }]
    };
}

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
