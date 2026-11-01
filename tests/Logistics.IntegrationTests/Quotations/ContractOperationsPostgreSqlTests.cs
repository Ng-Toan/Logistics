using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Quotations;

// Real PostgreSQL/production services and PDF renderer. Storage, encryption and
// external payment/mail boundaries below are test doubles: no SMTP or payment E2E claim.
[Collection(PostgreSqlCollection.Name)]
public sealed class ContractOperationsPostgreSqlTests
{
    private sealed class Protector : IContractEmailProtector
    {
        public string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }
    private sealed class Store : IContractFileStore
    {
        private readonly ConcurrentDictionary<string, byte[]> content = new();
        public Task<string> PutAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var key = Guid.NewGuid().ToString("N"); content[key] = bytes.ToArray(); return Task.FromResult(key);
        }
        public Task<byte[]> ReadAsync(string key, long length, string hash, CancellationToken ct)
        {
            var bytes = content[key];
            Assert.Equal(length, bytes.LongLength);
            Assert.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            return Task.FromResult(bytes.ToArray());
        }
    }
    private sealed class Payment : IContractDepositGateway
    {
        public Task<ContractDepositLink> GetOrCreateAsync(long id, CancellationToken ct)
            => Task.FromResult(new ContractDepositLink(id, "https://payment.example.invalid/test/" + id));
        public Task<ContractDepositState> ReadAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Transport(Func<Task<ContractTransportResult>> send) : IContractEmailTransport
    {
        public int Calls;
        public Task<ContractTransportResult> SendAsync(ContractEmailPayload payload, string link, CancellationToken ct)
        { Interlocked.Increment(ref Calls); return send(); }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly DatabaseMigrationTests.OwnedDatabase owned = new("test_log25_");
        public QuotationPostgreSqlFixture Data { get; private set; } = null!;
        private readonly Store store = new();
        private readonly Protector protector = new();
        public ContractDetail Pending { get; private set; } = null!;
        public static async Task<Fixture> Create(bool export = true, CustomerType customerType = CustomerType.Individual)
        {
            var f = new Fixture();
            try
            {
                f.owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
                f.Data = await QuotationPostgreSqlFixture.Create(f.owned.ConnectionString);
                await using (var db = await f.Data.Db())
                {
                    if(customerType==CustomerType.Business)
                    {
                        var customerId=await db.TransportRequests.Where(r=>r.Id==f.Data.RequestId).Select(r=>r.CustomerId).SingleAsync();
                        var customer=await db.Customers.SingleAsync(c=>c.Id==customerId);
                        customer.Type=customerType;customer.TaxCode="0123456789";await db.SaveChangesAsync();
                    }
                    var pickup = new Logistics.Domain.Entities.RequestStop { RequestId = f.Data.RequestId, StopType = StopType.Pickup,
                        SequenceNumber = 1, ContactName = "Test pickup", ContactPhone = "0901234567", Address = "Synthetic pickup",
                        Latitude = 10.77m, Longitude = 106.69m, LocationConfirmedAt = f.Data.Time.GetUtcNow() };
                    var delivery = new Logistics.Domain.Entities.RequestStop { RequestId = f.Data.RequestId, StopType = StopType.Delivery,
                        SequenceNumber = 2, ContactName = "Test delivery", ContactPhone = "0901234567", Address = "Synthetic delivery",
                        Latitude = 10.78m, Longitude = 106.70m, LocationConfirmedAt = f.Data.Time.GetUtcNow() };
                    db.RequestStops.AddRange(pickup, delivery); await db.SaveChangesAsync();
                    db.CargoLots.Add(new() { RequestId = f.Data.RequestId, PickupStopId = pickup.Id, DeliveryStopId = delivery.Id,
                        CargoCode = "TEST-CARGO", CargoName = "Synthetic cargo", Quantity = 1, Unit = "box", WeightKg = 1, VolumeM3 = 1 });
                    await db.SaveChangesAsync();
                }
                var quote = await f.Data.CreateDraft(); await f.Data.Publish(quote);
                var token = await f.Data.Token(quote.Quotation.Id);
                await using (var db = await f.Data.Db())
                    Assert.Equal(Logistics.Application.Quotations.QuotationPublicReplyResult.Recorded,
                        await new QuotationPublicReplyService(db, f.Data.Time).ReplyAsync(token, new() { Decision = "ACCEPTED" }, default));
                var input = new CreateContractInput(quote.Quotation.Id, new ContractTermsInput
                {
                    CustomerAddress = "Synthetic test address", CustomerRepresentative = "Test customer", CustomerTitle="Test role",
                    IssuerName = "Synthetic test issuer", IssuerAddress = "Synthetic issuer address",
                    IssuerTaxCode = "TEST-ONLY", IssuerRepresentative = "Test issuer",
                    LegalTerms = "Synthetic fixture only; not a legal contract", LegalTermsVersion = "test-v1"
                });
                var draft = await f.Command(null, "", input, (s, _) => s.CreateAsync(input, f.Data.Actor, default));
                if (!export) { f.Pending = draft; return f; }
                var version = new ContractVersionInput(draft.Contract.RowVersion);
                await using (var db = await f.Data.Db())
                    f.Pending = await f.Service(db).ExportAsync(draft.Contract.Id, version, f.Data.Actor, Guid.NewGuid().ToString("N"), default);
                var exported = Assert.Single(f.Pending.Files);
                ContractDownload pdf;
                await using (var db = await f.Data.Db()) pdf = await f.Service(db).DownloadAsync(draft.Contract.Id, exported.Id, default);
                await using (var db = await f.Data.Db())
                    f.Pending = await f.Service(db).AddEvidenceAsync(draft.Contract.Id, new(f.Pending.Contract.RowVersion),
                        new(1, "synthetic-evidence.pdf", "application/pdf", pdf.Bytes), f.Data.Actor, Guid.NewGuid().ToString("N"), default);
                return f;
            }
            catch { f.Dispose(); throw; }
        }
        public ContractService Service(LogisticsDbContext db) => new(db, new CurrentContractReader(db),
            new QuotationCommandRunner(db, Data.Time), store, new ContractEvidenceInspector(), new ContractPdfRenderer(),
            protector, Options.Create(new ContractBusinessOptions()), Data.Time);
        public ContractEmailProcessor Worker(LogisticsDbContext db, IContractEmailTransport transport) => new(db, protector,
            new Payment(), transport, Options.Create(new ContractEmailOptions { Enabled = true, PaymentPublicOrigin = "https://payment.example.invalid" }), Data.Time);
        public async Task<ContractDetail> Command(long? id, string action, object input,
            Func<ContractService, LogisticsDbContext, Task<ContractDetail>> command, string? key = null)
        {
            await using var db = await Data.Db();
            return await new QuotationCommandRunner(db, Data.Time).RunAsync(Data.Actor, "POST",
                id.HasValue ? $"/api/contracts/{id}/{action}" : "/api/contracts", key ?? Guid.NewGuid().ToString("N"), input,
                _ => command(Service(db), db), default);
        }
        public ContractSigningInput Signing() => new(Pending.Contract.RowVersion, Data.Time.GetUtcNow(), true);
        public Task<ContractDetail> Sign(string? key = null) => Command(Pending.Contract.Id, "sign", Signing(),
            (s, _) => s.SignAsync(Pending.Contract.Id, Signing(), Data.Actor, default), key);
        public void Dispose() => owned.Dispose();
    }

    [DbUpFact]
    public async Task Snapshot_type_is_from_server_and_remains_individual_when_master_changes()
    {
        using var f=await Fixture.Create(false);var d=f.Pending;
        Assert.Equal("INDIVIDUAL",d.Snapshot!.Customer.CustomerType);
        Assert.Equal(d.Snapshot.Customer.Name,d.Terms!.CustomerRepresentative);Assert.Empty(d.Terms.CustomerTitle);
        await using(var db=await f.Data.Db())
        {
            var customer=await db.Customers.SingleAsync(c=>c.Id==d.Snapshot.Customer.CustomerId);
            customer.Type=CustomerType.Business;customer.TaxCode="0123456789";customer.Phone="+84901234567";await db.SaveChangesAsync();
        }
        await using(var db=await f.Data.Db())Assert.Equal("INDIVIDUAL",(await f.Service(db).ReadAsync(d.Contract.Id,default)).Snapshot!.Customer.CustomerType);
        var input=new UpdateContractInput(d.Contract.RowVersion,d.Terms with {CustomerRepresentative="Forged signer",CustomerTitle="Fake title"});
        var updated=await f.Command(d.Contract.Id,"draft",input,(s,_)=>s.UpdateAsync(d.Contract.Id,input,f.Data.Actor,default));
        Assert.Equal("INDIVIDUAL",updated.Snapshot!.Customer.CustomerType);Assert.Equal(d.Snapshot.Customer.Phone,updated.Snapshot.Customer.Phone);
        Assert.Equal(d.Snapshot.Customer.Name,updated.Terms!.CustomerRepresentative);Assert.Empty(updated.Terms.CustomerTitle);
        await using(var db=await f.Data.Db())Assert.Equal("PENDING_CONFIRMATION",(await f.Service(db).ExportAsync(d.Contract.Id,new(updated.Contract.RowVersion),f.Data.Actor,Guid.NewGuid().ToString("N"),default)).Contract.Status);
    }
    [DbUpFact]
    public async Task Business_missing_signer_or_role_cannot_export_and_legacy_missing_type_requires_review()
    {
        using var f=await Fixture.Create(false,CustomerType.Business);var d=f.Pending;var id=d.Contract.Id;
        Assert.Equal("BUSINESS",d.Snapshot!.Customer.CustomerType);
        var input=new UpdateContractInput(d.Contract.RowVersion,d.Terms! with {CustomerRepresentative="",CustomerTitle=""});
        var updated=await f.Command(id,"draft",input,(s,_)=>s.UpdateAsync(id,input,f.Data.Actor,default));
        await using(var db=await f.Data.Db())await Assert.ThrowsAsync<ValidationException>(()=>f.Service(db).ExportAsync(id,new(updated.Contract.RowVersion),f.Data.Actor,Guid.NewGuid().ToString("N"),default));
        await using(var db=await f.Data.Db())
        {
            var row=await db.ContractSnapshotRecords.SingleAsync(s=>s.ContractId==id);
            var document=new ContractDocumentSnapshot(updated.Snapshot! with {Customer=updated.Snapshot.Customer with {CustomerType=null}},updated.Terms!);
            var payload=System.Text.Json.JsonSerializer.Serialize(document,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            row.SchemaVersion=3;row.Payload=System.Text.Json.JsonDocument.Parse(payload);await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET customer_snapshot=CAST({payload} AS jsonb) WHERE contract_id={id}");
        }
        await using(var db=await f.Data.Db())
        {
            var legacy=await f.Service(db).ReadAsync(id,default);Assert.Null(legacy.Snapshot!.Customer.CustomerType);Assert.Equal("NEEDS_REVIEW",legacy.Resolution);
            await Assert.ThrowsAsync<ConflictException>(()=>f.Service(db).ExportAsync(id,new(legacy.Contract.RowVersion),f.Data.Actor,Guid.NewGuid().ToString("N"),default));
            Assert.Empty(legacy.Files);
        }
    }

    [DbUpFact]
    public async Task Malformed_legacy_snapshot_returns_review_conflict_without_modification()
    {
        using var f=await Fixture.Create(false);var d=f.Pending;var id=d.Contract.Id;
        const string malformed="{\"data\":{\"requestId\":\"invalid\"},\"terms\":{}}";
        await using(var db=await f.Data.Db())
        {
            var row=await db.ContractSnapshotRecords.SingleAsync(s=>s.ContractId==id);row.Payload=System.Text.Json.JsonDocument.Parse(malformed);await db.SaveChangesAsync();
            Assert.Equal("NEEDS_REVIEW",(await f.Service(db).ReadAsync(id,default)).Resolution);
        }
        var input=new UpdateContractInput(d.Contract.RowVersion,d.Terms!);
        await Assert.ThrowsAsync<ConflictException>(()=>f.Command(id,"draft",input,(s,_)=>s.UpdateAsync(id,input,f.Data.Actor,default)));
        await using var check=await f.Data.Db();Assert.Equal(d.Contract.RowVersion,(await f.Service(check).ReadAsync(id,default)).Contract.RowVersion);
    }

    [DbUpFact]
    public async Task Evidence_reorder_delete_and_stale_writes_preserve_fixed_export_and_version()
    {
        using var f = await Fixture.Create(); var id = f.Pending.Contract.Id;
        var oldVersion = f.Pending.Contract.RowVersion;
        ContractDetail uploaded;
        await using (var db = await f.Data.Db())
        {
            var exported = Assert.Single(f.Pending.Files, x => x.Purpose == "EXPORTED_FOR_SIGNATURE");
            var pdf = await f.Service(db).DownloadAsync(id, exported.Id, default);
            uploaded = await f.Service(db).AddEvidenceAsync(id, new(oldVersion),
                new(1, "synthetic-second.pdf", "application/pdf", pdf.Bytes), f.Data.Actor, Guid.NewGuid().ToString("N"), default);
        }
        var ids = uploaded.Files.Where(x => x.Purpose == "SIGNED_EVIDENCE").Select(x => x.Id).Reverse().ToArray();
        var reordered = await f.Command(id, "evidence/order", new ContractFileOrderInput(uploaded.Contract.RowVersion, ids),
            (s, _) => s.ReorderAsync(id, new(uploaded.Contract.RowVersion, ids), f.Data.Actor, default));
        Assert.Equal(ids, reordered.Files.Where(x => x.Purpose == "SIGNED_EVIDENCE").Select(x => x.Id));
        var deleted = await f.Command(id, $"evidence/{ids[0]}/delete", new ContractVersionInput(reordered.Contract.RowVersion),
            (s, _) => s.DeleteEvidenceAsync(id, ids[0], new(reordered.Contract.RowVersion), f.Data.Actor, default));
        Assert.Equal(1, Assert.Single(deleted.Files, x => x.Purpose == "SIGNED_EVIDENCE").Position);
        Assert.Single(deleted.Files, x => x.Purpose == "EXPORTED_FOR_SIGNATURE");
        await Assert.ThrowsAsync<ConflictException>(() => f.Command(id, "evidence/order", new ContractFileOrderInput(oldVersion, ids),
            (s, _) => s.ReorderAsync(id, new(oldVersion, ids), f.Data.Actor, default)));
    }

    [DbUpFact]
    public async Task Signing_and_revision_race_commit_exactly_one_transition()
    {
        using var f = await Fixture.Create(); var id = f.Pending.Contract.Id;
        async Task<bool> Attempt(Func<Task<ContractDetail>> action)
        { try { await action(); return true; } catch (ConflictException) { return false; } }
        var result = await Task.WhenAll(Attempt(() => f.Sign()), Attempt(() => f.Command(id, "revisions",
            new ContractVersionInput(f.Pending.Contract.RowVersion),
            (s, _) => s.ReviseAsync(id, new(f.Pending.Contract.RowVersion), f.Data.Actor, default))));
        Assert.Single(result, success => success);
        await using var db = await f.Data.Db();
        var old = await db.Contracts.SingleAsync(c => c.Id == id);
        if (result[0])
        {
            Assert.Equal(ContractStatus.Active, old.Status); Assert.Single(await db.Contracts.ToArrayAsync());
            Assert.Single(await db.ContractEmailJobs.ToArrayAsync());
        }
        else
        {
            Assert.Equal(ContractStatus.Superseded, old.Status); Assert.Null(old.AcceptedAt);
            Assert.Empty(await db.ContractEmailJobs.ToArrayAsync());
            var revised = await db.Contracts.SingleAsync(c => c.Id != id);
            Assert.Equal(ContractStatus.Draft, revised.Status);
            Assert.Equal(revised.Id, (await db.CurrentContractRecords.SingleAsync()).ContractId);
        }
    }

    [DbUpFact]
    public async Task Rejection_keeps_documents_and_records_reason_actor_without_email_job()
    {
        using var f = await Fixture.Create(); var id = f.Pending.Contract.Id;
        var input = new ContractRejectionInput(f.Pending.Contract.RowVersion, "Synthetic customer refusal");
        var rejected = await f.Command(id, "reject", input, (s, _) => s.RejectAsync(id, input, f.Data.Actor, default));
        Assert.Equal("REJECTED", rejected.Contract.Status); Assert.Equal(f.Pending.Files.Count, rejected.Files.Count);
        await using var db = await f.Data.Db(); var response = await db.ContractResponses.SingleAsync();
        Assert.Equal(f.Data.Actor, response.RecordedBy); Assert.Equal(input.Reason, response.CustomerComment);
        Assert.Empty(await db.ContractEmailJobs.ToArrayAsync()); Assert.Empty(await db.CurrentContractRecords.ToArrayAsync());
    }

    [DbUpFact]
    public async Task Retry_schedule_and_resend_keep_first_success_deadline_and_same_link()
    {
        using var f = await Fixture.Create(); await f.Sign(); var id = f.Pending.Contract.Id;
        var calls = 0;
        var transport = new Transport(() => Task.FromResult(++calls <= 3
            ? new ContractTransportResult("FAILED", "TEST_TRANSIENT", true) : new ContractTransportResult("SENT", null)));
        foreach (var delay in new[] { 1, 5, 15 })
        {
            await using (var db = await f.Data.Db()) Assert.True(await f.Worker(db, transport).RunOneAsync(default));
            await using (var db = await f.Data.Db()) Assert.False(await f.Worker(db, transport).RunOneAsync(default));
            f.Data.Time.Advance(TimeSpan.FromMinutes(delay));
        }
        await using (var db = await f.Data.Db()) Assert.True(await f.Worker(db, transport).RunOneAsync(default));
        ContractDetail sent; string link;
        await using (var db = await f.Data.Db())
        {
            sent = await f.Service(db).ReadAsync(id, default); link = (await db.ContractEmailJobs.SingleAsync()).ProtectedLink!;
            Assert.Equal("SENT", sent.Delivery!.State); Assert.Equal(4, sent.Delivery.AttemptCount);
        }
        f.Data.Time.Advance(TimeSpan.FromHours(1));
        var input = new ContractResendInput(sent.Contract.RowVersion);
        await f.Command(id, "resend", input, (s, _) => s.ResendAsync(id, input, f.Data.Actor, default));
        await using (var db = await f.Data.Db()) Assert.True(await f.Worker(db, transport).RunOneAsync(default));
        await using var check = await f.Data.Db(); var after = await f.Service(check).ReadAsync(id, default);
        Assert.Equal(sent.Contract.SentAt, after.Contract.SentAt); Assert.Equal(sent.Contract.DepositDueAt, after.Contract.DepositDueAt);
        Assert.Equal(link, (await check.ContractEmailJobs.SingleAsync()).ProtectedLink);
    }

    [DbUpFact]
    public async Task Lost_transport_journal_becomes_unknown_on_restart_without_inventing_success()
    {
        using var f = await Fixture.Create(); await f.Sign();
        await using (var db = await f.Data.Db())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE public.contract_email_attempts ADD CONSTRAINT test_reject_ack CHECK(outcome<>'SENT')");
        var transport = new Transport(() => Task.FromResult(new ContractTransportResult("SENT", null)));
        await using (var db = await f.Data.Db())
            await Assert.ThrowsAsync<DbUpdateException>(() => f.Worker(db, transport).RunOneAsync(default));
        f.Data.Time.Advance(TimeSpan.FromSeconds(121));
        await using var restart = await f.Data.Db();
        Assert.False(await f.Worker(restart, transport).RunOneAsync(default));
        Assert.Equal(1, transport.Calls); Assert.Equal("UNKNOWN", (await restart.ContractEmailJobs.SingleAsync()).State);
        Assert.Equal("UNKNOWN", (await restart.ContractEmailAttempts.SingleAsync()).Outcome);
        Assert.Null((await restart.Contracts.SingleAsync()).SentAt);
    }

    [DbUpFact]
    public async Task Signing_replays_once_freezes_evidence_and_keeps_fixed_pdf_bytes()
    {
        using var f = await Fixture.Create(); var id = f.Pending.Contract.Id;
        var key = Guid.NewGuid().ToString("N"); var active = await f.Sign(key); var replay = await f.Sign(key);
        Assert.Equal("ACTIVE", active.Contract.Status); Assert.Equal(active.Contract.RowVersion, replay.Contract.RowVersion);
        await using var db = await f.Data.Db();
        Assert.Equal(1, await db.ContractSigningRecordRecords.CountAsync(s => s.ContractId == id));
        Assert.Equal(1, await db.ContractEmailJobs.CountAsync(j => j.ContractId == id));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == id && a.Action == "CONTRACT_SIGNING_RECORDED"));
        var evidence = await db.ContractDocumentSetRecords.SingleAsync(s => s.ContractId == id && s.Purpose == "SIGNED_EVIDENCE");
        Assert.NotNull(evidence.FrozenAt);
        var export = Assert.Single(active.Files, file => file.Purpose == "EXPORTED_FOR_SIGNATURE");
        var first = await f.Service(db).DownloadAsync(id, export.Id, default);
        var second = await f.Service(db).DownloadAsync(id, export.Id, default);
        Assert.Equal(first.Bytes, second.Bytes);
        await Assert.ThrowsAsync<ConflictException>(() => f.Command(id, "revisions", new ContractVersionInput(active.Contract.RowVersion),
            (s, _) => s.ReviseAsync(id, new(active.Contract.RowVersion), f.Data.Actor, default)));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.contract_document_sets SET frozen_at=NULL,frozen_by=NULL WHERE id={evidence.Id}"));
    }

    [DbUpFact]
    public async Task Failure_after_signing_rolls_back_active_freeze_audit_job_and_command()
    {
        using var f = await Fixture.Create(); var id = f.Pending.Contract.Id; var key = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Command(id, "sign", f.Signing(), async (s, _) =>
        { await s.SignAsync(id, f.Signing(), f.Data.Actor, default); throw new InvalidOperationException("Synthetic failure before commit"); }, key));
        await using (var db = await f.Data.Db())
        {
            Assert.Equal(ContractStatus.PendingConfirmation, (await db.Contracts.SingleAsync(c => c.Id == id)).Status);
            Assert.False(await db.ContractSigningRecordRecords.AnyAsync(s => s.ContractId == id));
            Assert.False(await db.ContractEmailJobs.AnyAsync(j => j.ContractId == id));
            Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == id && a.Action == "CONTRACT_SIGNING_RECORDED"));
            Assert.False(await db.IdempotencyRequests.AnyAsync(c => c.IdempotencyKey == key));
            Assert.Null((await db.ContractDocumentSetRecords.SingleAsync(s => s.ContractId == id && s.Purpose == "SIGNED_EVIDENCE")).FrozenAt);
        }
        Assert.Equal("ACTIVE", (await f.Sign(key)).Contract.Status);
    }

    [DbUpFact]
    public async Task Two_workers_send_one_job_and_unknown_never_retries_automatically()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Transport(async () => { entered.TrySetResult(); await release.Task; return new("UNKNOWN", "TEST_UNKNOWN"); });
        await using var first = await f.Data.Db(); await using var second = await f.Data.Db();
        var sending = f.Worker(first, transport).RunOneAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(await f.Worker(second, transport).RunOneAsync(default));
        }
        finally { release.TrySetResult(); }
        Assert.True(await sending); Assert.Equal(1, transport.Calls);
        await using var restarted = await f.Data.Db();
        Assert.False(await f.Worker(restarted, transport).RunOneAsync(default));
        Assert.Equal("UNKNOWN", (await restarted.ContractEmailJobs.SingleAsync()).State);
        Assert.Null((await restarted.Contracts.SingleAsync()).SentAt);
    }

    [DbUpFact]
    public async Task Durable_send_ack_recovers_after_business_metadata_write_fails_without_resending()
    {
        using var f = await Fixture.Create(); await f.Sign(); var id = f.Pending.Contract.Id;
        // Inject a failure ONLY in this owned disposable DB, after the transport journal.
        await using (var db = await f.Data.Db())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE public.contracts ADD CONSTRAINT test_reject_sent CHECK(sent_at IS NULL)");
        var transport = new Transport(() => Task.FromResult(new ContractTransportResult("SENT", null)));
        await using (var db = await f.Data.Db())
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => f.Worker(db, transport).RunOneAsync(default))).SqlState);
        await using (var db = await f.Data.Db())
        {
            var attempt = await db.ContractEmailAttempts.SingleAsync();
            Assert.Equal("SENT", attempt.Outcome); Assert.NotNull(attempt.TransportSuccessAt);
            Assert.Equal("PROCESSING", (await db.ContractEmailJobs.SingleAsync()).State);
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE public.contracts DROP CONSTRAINT test_reject_sent");
        }
        f.Data.Time.Advance(TimeSpan.FromSeconds(121));
        await using var restart = await f.Data.Db();
        Assert.False(await f.Worker(restart, transport).RunOneAsync(default));
        Assert.Equal(1, transport.Calls); Assert.Equal("SENT", (await restart.ContractEmailJobs.SingleAsync()).State);
        var contract = await restart.Contracts.SingleAsync(c => c.Id == id);
        Assert.Equal((await restart.ContractEmailAttempts.SingleAsync()).TransportSuccessAt, contract.SentAt);
        Assert.Equal(contract.SentAt!.Value.AddHours(48), contract.DepositDueAt);
    }
}
