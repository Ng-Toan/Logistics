using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Logistics.IntegrationTests.Contracts;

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
                    IssuerTaxCode = "0000000000", IssuerRepresentative = "Test issuer",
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
        public ContractService Service(LogisticsDbContext db, bool workflow = false) => new(db, new CurrentContractReader(db),
            new QuotationCommandRunner(db, Data.Time), store, new ContractEvidenceInspector(), new ContractPdfRenderer(),
            protector, Options.Create(new ContractBusinessOptions()), Data.Time, staffWorkflow: Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = workflow }));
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

    private sealed class ReviewActor(long id) : Logistics.Application.Staff.IStaffWorkflowActor
    {
        public long? AccountId => id;
        public AccountRole? Role => AccountRole.Admin;
    }
    private static async Task<ContractDetail> Review(Fixture f, ContractDetail detail, Logistics.Application.Staff.InternalReviewAction action, string? key = null)
        => await f.Command(detail.Contract.Id, "review-" + action, new { detail.Contract.RowVersion, action }, async (service, db) =>
        {
            var reviews = new Logistics.Infrastructure.Staff.InternalReviewService(db, new ReviewActor(f.Data.Actor),
                Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }), f.Data.Time,
                null!, service, new CurrentContractReader(db));
            return await reviews.ReviewContractAsync(detail.Contract.Id, detail.Contract.RowVersion, action, null, default);
        }, key);

    [DbUpFact]
    public async Task EligibleQuotationRequestsMatchVietnameseNameAndRequestCodeCaseInsensitively()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var fixture = await QuotationPostgreSqlFixture.Create(owned.ConnectionString);
        await using var db = await fixture.Db();
        var request = await db.TransportRequests.Include(r => r.Customer).SingleAsync(r => r.Id == fixture.RequestId);
        request.Customer.CustomerName = "Khách Hàng Kiểm Thử";
        await db.SaveChangesAsync();
        var read = new QuotationReadService(db);

        foreach (var term in new[] { request.RequestCode, request.Customer.CustomerName })
        {
            var lower = await read.GetEligibleRequestsAsync(" " + term.ToLowerInvariant() + " ", 1);
            var upper = await read.GetEligibleRequestsAsync(term.ToUpperInvariant(), 1);
            Assert.Contains(lower.Items, item => item.Id == request.Id);
            Assert.Equal(lower.Items.Select(item => item.Id), upper.Items.Select(item => item.Id));
        }
        Assert.Empty((await read.GetEligibleRequestsAsync("%_", 1)).Items);
    }

    [DbUpFact]
    public async Task ContractAndQuotationListsMatchVietnameseCaseInsensitivelyAndTreatWildcardsLiterally()
    {
        using var f = await Fixture.Create(false);
        await using var db = await f.Data.Db();
        var contract = await db.Contracts.Include(c => c.Request).ThenInclude(r => r.Customer)
            .Include(c => c.Quotation).SingleAsync(c => c.Id == f.Pending.Contract.Id);
        contract.Request.Customer.CustomerName = "Khách Hàng Kiểm Thử";
        await db.SaveChangesAsync();
        var contracts = f.Service(db);
        var quotations = new QuotationReadService(db);

        foreach (var term in new[] { contract.ContractNumber, contract.Request.RequestCode, contract.Request.Customer.CustomerName })
        {
            var lower = await contracts.ListAsync(" " + term.ToLowerInvariant() + " ", 1, default);
            var upper = await contracts.ListAsync(term.ToUpperInvariant(), 1, default);
            Assert.Contains(lower.Items, item => item.Id == contract.Id);
            Assert.Equal(lower.Items.Select(item => item.Id), upper.Items.Select(item => item.Id));
        }
        foreach (var term in new[] { contract.Quotation.QuotationNumber, contract.Request.RequestCode, contract.Request.Customer.CustomerName })
        {
            var lower = await quotations.GetPageAsync(new() { Search = " " + term.ToLowerInvariant() + " " });
            var upper = await quotations.GetPageAsync(new() { Search = term.ToUpperInvariant() });
            Assert.Contains(lower.Items, item => item.Id == contract.QuotationId);
            Assert.Equal(lower.Items.Select(item => item.Id), upper.Items.Select(item => item.Id));
        }
        Assert.Empty((await contracts.ListAsync("%_", 1, default)).Items);
        Assert.Empty((await quotations.GetPageAsync(new() { Search = "%_" })).Items);
    }

    [DbUpFact]
    public async Task CustomerCompanyEmailSurvivesNameEditAndDuplicateEmailAndStaleVersionStayBlocked()
    {
        using var f = await Fixture.Create(false);
        long id; DateTimeOffset? verified;
        await using (var db = await f.Data.Db())
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == f.Pending.Snapshot!.Customer.CustomerId);
            customer.Email = "owner@company.vn"; await db.SaveChangesAsync();
            await db.Entry(customer).ReloadAsync();
            customer.EmailVerifiedAt = f.Data.Time.GetUtcNow(); await db.SaveChangesAsync();
            await db.Entry(customer).ReloadAsync(); id = customer.Id; verified = customer.EmailVerifiedAt;
            Assert.NotNull(verified);
        }
        async Task<Logistics.Contracts.Customers.CustomerResponse> Update(string email, long version)
        {
            await using var db = await f.Data.Db();
            var service = new Logistics.Infrastructure.Customers.CustomerService(db, new(),
                Options.Create(new Logistics.Infrastructure.Customers.CustomerEmailVerificationOptions()), f.Data.Time,
                new QuotationPostgreSqlFixture.FakeSender());
            return await service.UpdateAsync(id, new() { CustomerName = "Updated synthetic customer", CustomerType = "INDIVIDUAL",
                Phone = "0901234567", Email = email, RowVersion = version });
        }
        long version;
        await using (var db = await f.Data.Db()) version = (await db.Customers.SingleAsync(c => c.Id == id)).RowVersion;
        var updated = await Update("owner@company.vn", version);
        await using (var db = await f.Data.Db())
        {
            Assert.Equal(verified, (await db.Customers.SingleAsync(c => c.Id == id)).EmailVerifiedAt);
            db.Customers.Add(new() { CustomerCode = "LOG38-DUP", CustomerName = "Other synthetic customer", Type = CustomerType.Individual,
                Phone = "0901234567", Email = "used1@outlook.com" }); await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ConflictException>(() => Update("owner@company.vn", version));
        await Assert.ThrowsAsync<ConflictException>(() => Update("used1@outlook.com", updated.RowVersion));
        var changed = await Update("fresh@outlook.com", updated.RowVersion);
        await using (var db = await f.Data.Db()) Assert.Null((await db.Customers.SingleAsync(c => c.Id == id)).EmailVerifiedAt);
    }

    [DbUpFact]
    public async Task IncompleteApprovalRollsBackAndApprovedDraftRepairInvalidatesReviewBeforeReexport()
    {
        using var f = await Fixture.Create(false); var draft = f.Pending; var id = draft.Contract.Id;
        var input = new UpdateContractInput(draft.Contract.RowVersion, draft.Terms! with { LegalTerms = "", LegalTermsVersion = "" });
        draft = await f.Command(id, "draft", input, (service, _) => service.UpdateAsync(id, input, f.Data.Actor, default));
        var pending = await Review(f, draft, Logistics.Application.Staff.InternalReviewAction.Submit);
        long auditBefore;
        await using (var db = await f.Data.Db()) auditBefore = await db.AuditLogs.CountAsync();
        var error = await Assert.ThrowsAsync<ValidationException>(() => Review(f, pending, Logistics.Application.Staff.InternalReviewAction.Approve));
        Assert.Contains("Terms.LegalTerms", error.Errors.Keys);
        await using (var db = await f.Data.Db())
        {
            Assert.Equal(auditBefore, await db.AuditLogs.CountAsync());
            var after = await f.Service(db).ReadAsync(id, default);
            Assert.Equal("PENDING_REVIEW", after.Contract.InternalReview!.Status);
            Assert.Equal(pending.Contract.RowVersion, after.Contract.RowVersion);
        }
        var blocked = new UpdateContractInput(pending.Contract.RowVersion, f.Pending.Terms!);
        await Assert.ThrowsAsync<ConflictException>(() => f.Command(id, "draft", blocked, (service, _) => service.UpdateAsync(id, blocked, f.Data.Actor, default)));
        // Legacy DRAFT/APPROVED persisted before this fix must be recoverable.
        await using (var db = await f.Data.Db())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET internal_review_status='APPROVED', internal_review_decided_by={f.Data.Actor}, internal_review_decided_at={f.Data.Time.GetUtcNow()} WHERE contract_id={id}");
        await using (var db = await f.Data.Db()) draft = await f.Service(db).ReadAsync(id, default);
        input = new(draft.Contract.RowVersion, f.Pending.Terms! with { LegalTermsVersion = "" });
        var repairKey = Guid.NewGuid().ToString("N");
        var repaired = await f.Command(id, "draft", input, (service, _) => service.UpdateAsync(id, input, f.Data.Actor, default), repairKey);
        var replayed = await f.Command(id, "draft", input, (service, _) => service.UpdateAsync(id, input, f.Data.Actor, default), repairKey);
        Assert.Equal(repaired.Contract.RowVersion, replayed.Contract.RowVersion);
        await Assert.ThrowsAsync<ConflictException>(() => f.Command(id, "draft", input, (service, _) => service.UpdateAsync(id, input, f.Data.Actor, default)));
        await using (var db = await f.Data.Db()) auditBefore = await db.AuditLogs.CountAsync();
        var rollbackInput = new UpdateContractInput(repaired.Contract.RowVersion, repaired.Terms! with { Notes = "Synthetic rollback edit" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Command(id, "draft", rollbackInput, async (service, _) =>
        {
            await service.UpdateAsync(id, rollbackInput, f.Data.Actor, default);
            throw new InvalidOperationException("Synthetic failure after all update/audit writes");
        }));
        await using (var db = await f.Data.Db())
        {
            var afterRollback = await f.Service(db).ReadAsync(id, default);
            Assert.Equal(repaired.Contract.RowVersion, afterRollback.Contract.RowVersion);
            Assert.Equal(repaired.Terms, afterRollback.Terms);
            Assert.Equal(auditBefore, await db.AuditLogs.CountAsync());
        }
        Assert.Equal("NOT_SUBMITTED", repaired.Contract.InternalReview!.Status);
        Assert.Null(repaired.Contract.InternalReview.DecidedBy);
        Assert.True(repaired.Contract.RowVersion > draft.Contract.RowVersion);
        await using (var db = await f.Data.Db())
            await Assert.ThrowsAsync<ConflictException>(() => f.Service(db, true).ExportAsync(id, new(repaired.Contract.RowVersion), f.Data.Actor, Guid.NewGuid().ToString("N"), default));
        pending = await Review(f, repaired, Logistics.Application.Staff.InternalReviewAction.Submit);
        var approved = await Review(f, pending, Logistics.Application.Staff.InternalReviewAction.Approve);
        Assert.Equal("APPROVED", approved.Contract.InternalReview!.Status);
        Assert.Equal("", approved.Terms!.LegalTermsVersion);
        await using (var db = await f.Data.Db())
            Assert.Equal("PENDING_CONFIRMATION", (await f.Service(db, true).ExportAsync(id, new(approved.Contract.RowVersion), f.Data.Actor, Guid.NewGuid().ToString("N"), default)).Contract.Status);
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

    private static readonly VnPayOptions DepositOptions = new()
    {
        TmnCode = "TESTCODE", HashSecret = "fixture-only-key-not-a-real-merchant-secret",
        PaymentUrl = "https://example.invalid/pay", QueryUrl = "https://example.invalid/query",
        ReturnUrl = "https://example.invalid/deposit/return", QueryIpAddress = "127.0.0.1"
    };
    private static DepositPaymentService DepositService(LogisticsDbContext db, TimeProvider time,
        VnPayOptions? options = null, HttpClient? http = null)
    {
        var current = Options.Create(options ?? DepositOptions);
        var links = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), time);
        return new(db, links, new VnPayQueryClient(http ?? new HttpClient(), current, time), current, time);
    }

    [DbUpFact]
    public async Task Deposit_link_reuses_pending_and_signed_ipn_advances_request_once()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using (var db = await f.Data.Db())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        string link;
        await using (var db = await f.Data.Db())
            link = (await new ContractDepositGateway(db, new Protector(),
                Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time)
                .GetOrCreateAsync(id, default)).Url;
        var token = new Uri(link).Query[7..];
        await using var caller = await f.Data.Db();
        var service = DepositService(caller, f.Data.Time);
        var trips = new Logistics.Infrastructure.Trips.TripManagementService(caller, f.Data.Time);
        Assert.DoesNotContain(await trips.EligibleRequestsAsync(default), r => r.Id == f.Data.RequestId);
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.NotFoundException>(
            () => trips.PreviewAsync(f.Data.RequestId, default));
        Assert.Equal(link, (await new ContractDepositGateway(caller, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time)
            .GetOrCreateAsync(id, default)).Url);
        Assert.Equal("AWAITING_PAYMENT", (await service.ReadPublicAsync(token, default))!.State);
        var first = await service.BeginAsync(token, "127.0.0.1", default);
        Assert.False(first.Reused);
        Assert.Equal("PROCESSING", (await service.ReadPublicAsync(token, default))!.State);
        var second = await service.BeginAsync(token, "127.0.0.1", default);
        Assert.True(second.Reused); Assert.Equal(first.Url, second.Url);
        var payment = await caller.PaymentTransactions.SingleAsync(p => p.ContractId == id);
        var fields = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = payment.MerchantReference!,
            ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(),
            ["vnp_ResponseCode"] = "00", ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456", ["vnp_PayDate"] = "20300101070100"
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), DepositOptions.HashSecret);
        Assert.Equal("97", (await service.ProcessIpnAsync(new Dictionary<string, string>(fields)
            { ["vnp_Amount"] = "1" }, default)).RspCode);
        fields["vnp_Amount"] = "1";
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), DepositOptions.HashSecret);
        Assert.Equal("04", (await service.ProcessIpnAsync(fields, default)).RspCode);
        fields["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString();
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), DepositOptions.HashSecret);
        Assert.Equal("00", (await service.ProcessIpnAsync(fields, default)).RspCode);
        Assert.Equal("02", (await service.ProcessIpnAsync(fields, default)).RspCode);
        caller.ChangeTracker.Clear();
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,
            (await caller.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
        Assert.Equal(PaymentStatus.Success, (await caller.PaymentTransactions.SingleAsync(p => p.Id == payment.Id)).Status);
        Assert.Single(await caller.PaymentCallbackLogs.Where(p => p.PaymentTransactionId == payment.Id).ToListAsync());
        Assert.Contains(await trips.EligibleRequestsAsync(default), r => r.Id == f.Data.RequestId);
        Assert.Equal(f.Data.RequestId, (await trips.PreviewAsync(f.Data.RequestId, default)).RequestId);
        await using var tripTransaction = await caller.Database.BeginTransactionAsync();
        await caller.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={f.Data.RequestId} FOR UPDATE");
        await new TripDepositGuard(caller).EnsureEligibleAsync(f.Data.RequestId, default);
        caller.Trips.Add(new Logistics.Domain.Entities.Trip
        {
            RequestId = f.Data.RequestId, TripCode = "KAN58-TEST-" + Guid.NewGuid().ToString("N")[..12],
            PlannedStartAt = f.Data.Time.GetUtcNow().AddDays(1)
        });
        await caller.SaveChangesAsync();
        await tripTransaction.CommitAsync();
        Assert.Equal(1, await caller.Trips.CountAsync(t => t.RequestId == f.Data.RequestId));
    }

    [DbUpFact]
    public async Task Missing_gateway_settings_cannot_create_a_payment()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        var gateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        var token = new Uri((await gateway.GetOrCreateAsync(id, default)).Url).Query[7..];
        Assert.Equal("UNAVAILABLE", (await DepositService(db, f.Data.Time, new VnPayOptions())
            .ReadPublicAsync(token, default))!.State);
        await Assert.ThrowsAsync<ContractUnavailableException>(() =>
            DepositService(db, f.Data.Time, new VnPayOptions()).BeginAsync(token, "127.0.0.1", default));
        Assert.False(await db.PaymentTransactions.AnyAsync(p => p.ContractId == id));
    }

    [DbUpFact]
    public async Task Expiry_preserves_signed_contract_and_current_pointer_without_canceling_request()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        var firstSent = DateTimeOffset.UtcNow.AddHours(-49);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={firstSent},deposit_due_at={firstSent.AddHours(48)} WHERE contract_id={id}");
        Assert.Equal(1, await DepositService(db, f.Data.Time, new VnPayOptions()).ExpireDueAsync(default));
        db.ChangeTracker.Clear();
        var contract = await db.Contracts.SingleAsync(c => c.Id == id);
        Assert.Equal(ContractStatus.ExpiredUnpaidDeposit, contract.Status);
        Assert.NotNull(contract.AcceptedAt);
        Assert.Equal(id, (await db.CurrentContractRecords.SingleAsync(c => c.RequestId == f.Data.RequestId)).ContractId);
        Assert.Equal(TransportRequestStatus.Approved, (await db.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
    }

    [DbUpFact]
    public async Task Concurrent_payment_starts_return_one_stored_merchant_reference()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using (var db = await f.Data.Db())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        string token;
        await using (var db = await f.Data.Db())
            token = new Uri((await new ContractDepositGateway(db, new Protector(),
                Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time)
                .GetOrCreateAsync(id, default)).Url).Query[7..];
        async Task<DepositPaymentRedirect> Start()
        {
            await using var context = await f.Data.Db();
            return await DepositService(context, f.Data.Time).BeginAsync(token, "127.0.0.1", default);
        }
        var both = await Task.WhenAll(Start(), Start());
        Assert.Equal(both[0].Url, both[1].Url);
        Assert.Single(both, x => !x.Reused);
        await using var check = await f.Data.Db();
        Assert.Single(await check.PaymentTransactions.Where(p => p.ContractId == id).ToListAsync());
    }

    private sealed class QueryHandler(Dictionary<string, string> fields) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal(HttpMethod.Post, request.Method);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = System.Net.Http.Json.JsonContent.Create(fields) });
        }
    }

    [DbUpFact]
    public async Task Signed_querydr_can_recover_missing_ipn_without_return_writing_success()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        var gateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        var token = new Uri((await gateway.GetOrCreateAsync(id, default)).Url).Query[7..];
        await DepositService(db, f.Data.Time).BeginAsync(token, "127.0.0.1", default);
        var payment = await db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == id);
        var browserReturn = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = payment.MerchantReference!,
            ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(),
            ["vnp_ResponseCode"] = "00", ["vnp_TransactionStatus"] = "00"
        };
        browserReturn["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(browserReturn), DepositOptions.HashSecret);
        Assert.Equal("VERIFYING", (await DepositService(db, f.Data.Time).ReadReturnAsync(browserReturn, default))!.State);
        Assert.Equal(PaymentStatus.Pending, (await db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Status);
        var fields = new Dictionary<string, string>
        {
            ["vnp_ResponseId"] = Guid.NewGuid().ToString("N"),
            ["vnp_ResponseCode"] = "00", ["vnp_Message"] = "Success",
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = payment.MerchantReference!,
            ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(),
            ["vnp_BankCode"] = "NCB", ["vnp_PayDate"] = "20300101070100",
            ["vnp_TransactionNo"] = "987654", ["vnp_TransactionType"] = "01",
            ["vnp_TransactionStatus"] = "00", ["vnp_OrderInfo"] = "Deposit"
        };
        var ordered = new[] { "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message",
            "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode", "vnp_PayDate",
            "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus", "vnp_OrderInfo",
            "vnp_PromotionCode", "vnp_PromotionAmount" };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(string.Join("|", ordered.Select(k => fields.GetValueOrDefault(k, ""))), DepositOptions.HashSecret);
        Assert.NotEqual("PAID", (await gateway.ReadAsync(id, default)).State);
        var handler = new QueryHandler(fields);
        var state = await DepositService(db, f.Data.Time, http: new HttpClient(handler)).CheckResultAsync(id, default);
        Assert.Equal("PAID", state.State);
        Assert.Equal(1, handler.Calls);
        db.ChangeTracker.Clear();
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,
            (await db.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
    }

    [DbUpFact]
    public async Task Recovery_worker_queries_an_expired_payment_session_before_contract_deadline()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        var gateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        var token = new Uri((await gateway.GetOrCreateAsync(id, default)).Url).Query[7..];
        await DepositService(db, f.Data.Time).BeginAsync(token, "127.0.0.1", default);
        var payment = await db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == id);
        var fields = new Dictionary<string, string>
        {
            ["vnp_ResponseId"] = Guid.NewGuid().ToString("N"), ["vnp_Command"] = "querydr",
            ["vnp_ResponseCode"] = "00", ["vnp_Message"] = "Success",
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = payment.MerchantReference!,
            ["vnp_Amount"] = ((long)(payment.ExpectedAmount * 100)).ToString(),
            ["vnp_BankCode"] = "NCB", ["vnp_PayDate"] = "20300101070100",
            ["vnp_TransactionNo"] = "987655", ["vnp_TransactionType"] = "01",
            ["vnp_TransactionStatus"] = "00", ["vnp_OrderInfo"] = "Deposit"
        };
        var signed = new[] { "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message",
            "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode", "vnp_PayDate",
            "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus", "vnp_OrderInfo",
            "vnp_PromotionCode", "vnp_PromotionAmount" };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(string.Join("|", signed.Select(k => fields.GetValueOrDefault(k, ""))), DepositOptions.HashSecret);
        f.Data.Time.Advance(TimeSpan.FromMinutes(16));
        var handler = new QueryHandler(fields);
        Assert.Equal(0, await DepositService(db, f.Data.Time, http: new HttpClient(handler)).ExpireDueAsync(default));
        db.ChangeTracker.Clear();
        Assert.Equal(1, handler.Calls);
        Assert.Equal(PaymentStatus.Success,
            (await db.PaymentTransactions.SingleAsync(p => p.Id == payment.Id)).Status);
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,
            (await db.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
    }

    [DbUpFact]
    public async Task Email_retry_keeps_the_same_public_link_and_never_creates_payment()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        var links = new List<string>();
        var sends = 0;
        await using var db = await f.Data.Db();
        var gateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        var transport = new Transport(() =>
        {
            sends++;
            return Task.FromResult(sends == 1
                ? new ContractTransportResult("FAILED", "SYNTHETIC", true)
                : new ContractTransportResult("SENT", null));
        });
        var worker = new ContractEmailProcessor(db, new Protector(), gateway, transport,
            Options.Create(new ContractEmailOptions { Enabled = true, PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        Assert.True(await worker.RunOneAsync(default));
        var restartedGateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://changed.invalid" }), f.Data.Time);
        links.Add((await restartedGateway.GetOrCreateAsync(id, default)).Url);
        f.Data.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await worker.RunOneAsync(default));
        links.Add((await gateway.GetOrCreateAsync(id, default)).Url);
        Assert.Equal(links[0], links[1]);
        Assert.StartsWith("https://example.invalid/deposit?token=", links[1], StringComparison.Ordinal);
        Assert.Equal(2, sends);
        Assert.False(await db.PaymentTransactions.AnyAsync(p => p.ContractId == id));
        Assert.Equal((await db.Contracts.SingleAsync(c => c.Id == id)).SentAt!.Value.AddHours(48),
            (await db.Contracts.SingleAsync(c => c.Id == id)).DepositDueAt);
    }

    [DbUpFact]
    public async Task Expiry_worker_does_not_close_a_pending_in_time_payment()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        var gateway = new ContractDepositGateway(db, new Protector(),
            Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time);
        var token = new Uri((await gateway.GetOrCreateAsync(id, default)).Url).Query[7..];
        await DepositService(db, f.Data.Time).BeginAsync(token, "127.0.0.1", default);
        f.Data.Time.Advance(TimeSpan.FromHours(49));
        Assert.Equal(0, await DepositService(db, f.Data.Time, new VnPayOptions()).ExpireDueAsync(default));
        db.ChangeTracker.Clear();
        Assert.Equal(ContractStatus.Active, (await db.Contracts.SingleAsync(c => c.Id == id)).Status);
        Assert.Equal(PaymentStatus.Pending, (await db.PaymentTransactions.SingleAsync(p => p.ContractId == id)).Status);
    }

    [DbUpFact]
    public async Task Deposit_callback_cannot_confirm_a_different_payment_purpose()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        var now = f.Data.Time.GetUtcNow();
        var contract = await db.Contracts.AsNoTracking().SingleAsync(c => c.Id == id);
        // Signing this fixture does not pay a deposit. LOG-34 uses actual receipts,
        // so its valid final-payment amount is the full contract total here.
        Assert.False(await db.PaymentTransactions.AnyAsync(p => p.ContractId == id));
        var remaining = contract.TotalAmount;
        var merchantReference = Guid.NewGuid().ToString("N");
        db.PaymentTransactions.Add(new Logistics.Domain.Entities.PaymentTransaction
        {
            ContractId = id, Purpose = PaymentPurpose.FinalPayment, Provider = "VNPAY_SANDBOX",
            Status = PaymentStatus.Pending, ExpectedAmount = remaining,
            MerchantReference = merchantReference, GatewayCreatedAt = now,
            GatewayExpiresAt = now.AddMinutes(15), GatewayIp = "127.0.0.1",
            PaymentUrl = "https://example.invalid/pay", CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var fields = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = merchantReference,
            ["vnp_Amount"] = ((long)(remaining * 100)).ToString(), ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00", ["vnp_TransactionNo"] = "246810",
            ["vnp_PayDate"] = "20300101070100"
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), DepositOptions.HashSecret);
        Assert.Equal("01", (await DepositService(db, f.Data.Time).ProcessIpnAsync(fields, default)).RspCode);
        db.ChangeTracker.Clear();
        Assert.Equal(PaymentStatus.Pending,
            (await db.PaymentTransactions.SingleAsync(p => p.MerchantReference == merchantReference)).Status);
        Assert.Equal(TransportRequestStatus.Approved,
            (await db.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
    }

    [DbUpFact]
    public async Task Unknown_deposit_token_cannot_read_or_start_a_payment()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using var db = await f.Data.Db();
        var service = DepositService(db, f.Data.Time);
        var unknownToken = new string('A', 43);

        Assert.Null(await service.ReadPublicAsync(unknownToken, default));
        await Assert.ThrowsAsync<ContractUnavailableException>(() =>
            service.BeginAsync(unknownToken, "127.0.0.1", default));
        Assert.False(await db.PaymentTransactions.AnyAsync(p => p.ContractId == id));
    }

    [DbUpFact]
    public async Task In_time_ipn_and_expiry_worker_preserve_one_successful_deposit()
    {
        using var f = await Fixture.Create(); await f.Sign();
        var id = f.Pending.Contract.Id;
        await using (var setup = await f.Data.Db())
            await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={f.Data.Time.GetUtcNow()},deposit_due_at={f.Data.Time.GetUtcNow().AddHours(48)} WHERE contract_id={id}");
        string token;
        await using (var setup = await f.Data.Db())
            token = new Uri((await new ContractDepositGateway(setup, new Protector(),
                Options.Create(new ContractEmailOptions { PaymentPublicOrigin = "https://example.invalid" }), f.Data.Time)
                .GetOrCreateAsync(id, default)).Url).Query[7..];
        await using (var setup = await f.Data.Db())
            await DepositService(setup, f.Data.Time).BeginAsync(token, "127.0.0.1", default);
        string reference;
        decimal amount;
        await using (var setup = await f.Data.Db())
        {
            var payment = await setup.PaymentTransactions.AsNoTracking().SingleAsync(p => p.ContractId == id);
            reference = payment.MerchantReference!;
            amount = payment.ExpectedAmount;
        }
        var fields = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = DepositOptions.TmnCode, ["vnp_TxnRef"] = reference,
            ["vnp_Amount"] = ((long)(amount * 100)).ToString(),
            ["vnp_ResponseCode"] = "00", ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456", ["vnp_PayDate"] = "20300101070100"
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), DepositOptions.HashSecret);
        f.Data.Time.Advance(TimeSpan.FromHours(49));

        async Task<DepositCallbackResult> Ipn()
        {
            await using var context = await f.Data.Db();
            return await DepositService(context, f.Data.Time).ProcessIpnAsync(fields, default);
        }
        async Task<int> Expire()
        {
            await using var context = await f.Data.Db();
            return await DepositService(context, f.Data.Time, new VnPayOptions()).ExpireDueAsync(default);
        }
        var ipn = Ipn();
        var expiry = Expire();
        Assert.Equal("00", (await ipn).RspCode);
        Assert.Equal(0, await expiry);
        await using var check = await f.Data.Db();
        Assert.Equal(ContractStatus.Active, (await check.Contracts.SingleAsync(c => c.Id == id)).Status);
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,
            (await check.TransportRequests.SingleAsync(r => r.Id == f.Data.RequestId)).Status);
        Assert.Single(await check.PaymentTransactions.Where(p => p.ContractId == id && p.Status == PaymentStatus.Success).ToListAsync());
    }
}
