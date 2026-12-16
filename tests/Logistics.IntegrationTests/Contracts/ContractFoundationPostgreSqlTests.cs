using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Quotations;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Logistics.IntegrationTests.Contracts;

// Compiled only; selecting these opt-in facts writes synthetic data to the verified
// test_log25_* DB. No migrations, SMTP, PDF or production storage are invoked.
[Collection(PostgreSqlCollection.Name)]
public sealed class ContractFoundationPostgreSqlTests
{
 [Log25PostgreSqlWriteFact]
 public async Task Concurrent_signing_and_price_revision_cannot_both_commit()
 {
  var (f,a,_)=await Setup(); long evidence;
  await using(var seed=await f.Db()) {
   await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION' WHERE contract_id={a.Id}");
   seed.CurrentContractRecords.Add(new() {RequestId=f.RequestId,ContractId=a.Id});
   var set=new ContractDocumentSet {ContractId=a.Id,Purpose="SIGNED_EVIDENCE",CreatedAt=f.Time.GetUtcNow(),CreatedBy=f.Actor};
   seed.ContractDocumentSetRecords.Add(set);await seed.SaveChangesAsync(); evidence=set.Id;
   seed.ContractDocumentFileRecords.Add(new() {Position=1,ContractId=a.Id,SetId=evidence,StorageKey="TEST-RACE-"+Guid.NewGuid(),OriginalName="synthetic.pdf",ContentType="application/pdf",ByteLength=1,Sha256=new string('e',64),UploadedAt=f.Time.GetUtcNow(),UploadedBy=f.Actor});
   await seed.SaveChangesAsync();
   await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_sets SET frozen_at={f.Time.GetUtcNow()},frozen_by={f.Actor} WHERE id={evidence}");
  }
  QuotationRevisionContext context;
  await using(var db=await f.Db()) context=await new QuotationRevisionService(db,new QuotationDraftService(db,new QuotationReadService(db),f.Time),new ContractPriceRevisionGuard(db,f.Time)).ContextAsync(a.QuotationId,default);
  async Task<bool> Sign() {
   await using var db=await f.Db();await using var tx=await db.Database.BeginTransactionAsync();
   await db.Database.ExecuteSqlInterpolatedAsync($"SELECT request_id FROM public.transport_requests WHERE request_id={f.RequestId} FOR UPDATE");
   try {
    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}");
    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},{evidence},{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)");
    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='ACTIVE' WHERE contract_id={a.Id}");
    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_email_jobs(contract_id,protected_payload,available_at,created_at) VALUES ({a.Id},'SYNTHETIC-NOT-AN-EMAIL',{f.Time.GetUtcNow()},{f.Time.GetUtcNow()})");
    await tx.CommitAsync();return true;
   } catch(Npgsql.PostgresException e) when(e.SqlState is "P1514" or "P1511" or "P1503") {return false;}
  }
  async Task<bool> Revise() {
   await using var db=await f.Db();
   var input=new CreateQuotationRevisionRequest {RequestId=f.RequestId,SourceRowVersion=context.RowVersion,
    PendingContractId=context.PendingContractId,ContractRowVersion=context.ContractRowVersion,Items=f.Input().Items};
   var service=new QuotationRevisionService(db,new QuotationDraftService(db,new QuotationReadService(db),f.Time),new ContractPriceRevisionGuard(db,f.Time));
   try {
    await new QuotationCommandRunner(db,f.Time).RunAsync(f.Actor,"POST",$"/api/quotations/{a.QuotationId}/revisions",Guid.NewGuid().ToString("N"),input,
     _=>service.CreateAsync(a.QuotationId,f.Actor,input,default),default);return true;
   } catch(Logistics.Application.Common.Exceptions.ConflictException) {return false;}
  }
  var results=await Task.WhenAll(Sign(),Revise());Assert.Single(results,r=>r);
  await using var check=await f.Db();var contract=await check.Contracts.SingleAsync(c=>c.Id==a.Id);
  if(results[0]) {
   Assert.Equal(ContractStatus.Active,contract.Status);Assert.Equal(1,await check.Quotations.CountAsync(q=>q.RequestId==f.RequestId));
   Assert.True(await check.ContractSigningRecordRecords.AnyAsync(r=>r.ContractId==a.Id));
  } else {
   Assert.Equal(ContractStatus.Superseded,contract.Status);Assert.Equal(2,await check.Quotations.CountAsync(q=>q.RequestId==f.RequestId));
   Assert.False(await check.ContractSigningRecordRecords.AnyAsync(r=>r.ContractId==a.Id));Assert.Null(contract.AcceptedAt);
  }
 }
 [Log25PostgreSqlWriteFact]
 public async Task Historical_contract_without_current_or_documents_cannot_be_deleted()
 {
  var (f,_,history)=await Setup(); await using var db=await f.Db();
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='SUPERSEDED' WHERE contract_id={history.Id}");
  var error=await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.contracts WHERE contract_id={history.Id}"));
  Assert.Equal("P1511",error.SqlState);
  Assert.True(await db.Contracts.AnyAsync(c=>c.Id==history.Id));
 }
 [Log25PostgreSqlWriteFact]
 public async Task Revision_command_replays_once_and_rolls_back_withdrawal_when_draft_creation_fails()
 {
  var (f,a,_)=await Setup();
  await using(var seed=await f.Db()) {
   await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION' WHERE contract_id={a.Id}");
   seed.CurrentContractRecords.Add(new() {RequestId=f.RequestId,ContractId=a.Id}); await seed.SaveChangesAsync();
  }
  async Task<QuotationRevisionContext> Context() {
   await using var db=await f.Db();
   return await new QuotationRevisionService(db,new QuotationDraftService(db,new QuotationReadService(db),f.Time),new ContractPriceRevisionGuard(db,f.Time)).ContextAsync(a.QuotationId,default);
  }
  var context=await Context(); Assert.True(context.CanRevise);
  CreateQuotationRevisionRequest Input(long? pricing=null)=>new() {
   RequestId=f.RequestId,SourceRowVersion=context.RowVersion,PendingContractId=context.PendingContractId,
   ContractRowVersion=context.ContractRowVersion,PricingRuleId=pricing,Items=f.Input().Items
  };
  async Task<QuotationDetailResponse> Run(CreateQuotationRevisionRequest input,string key) {
   await using var db=await f.Db();
   var service=new QuotationRevisionService(db,new QuotationDraftService(db,new QuotationReadService(db),f.Time),new ContractPriceRevisionGuard(db,f.Time));
   return await new QuotationCommandRunner(db,f.Time).RunAsync(f.Actor,"POST",$"/api/quotations/{a.QuotationId}/revisions",key,input,
    _=>service.CreateAsync(a.QuotationId,f.Actor,input,default),default);
  }
  await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ValidationException>(()=>Run(Input(long.MaxValue),Guid.NewGuid().ToString("N")));
  Assert.True((await Context()).CanRevise); // failure after withdrawal must restore quote/contract/current
  var input=Input();var key=Guid.NewGuid().ToString("N");
  var created=await Run(input,key);var replay=await Run(input,key);
  Assert.Equal(created.Quotation.Id,replay.Quotation.Id); Assert.Equal(2,created.Quotation.VersionNumber);
  await using var check=await f.Db();
  Assert.Equal(2,await check.Quotations.CountAsync(q=>q.RequestId==f.RequestId));
  Assert.Equal(ContractStatus.Superseded,(await check.Contracts.SingleAsync(c=>c.Id==a.Id)).Status);
  Assert.False(await check.CurrentContractRecords.AnyAsync(c=>c.RequestId==f.RequestId));
  Assert.Single(await check.AuditLogs.Where(l=>l.EntityId==a.Id && l.Action=="CONTRACT_WITHDRAWN_FOR_PRICE_REVISION").ToArrayAsync());
  // Database signing guard rejects even a direct attempt after the transition.
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>check.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},0,{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)"));
 }
 private static async Task<(QuotationPostgreSqlFixture F, Contract First, Contract Second)> Setup()
 {
  var f = await QuotationPostgreSqlFixture.Create(); var draft = await f.CreateDraft();
  await f.Publish(draft); var token = await f.Token(draft.Quotation.Id);
  await using var db = await f.Db();
  Assert.Equal(QuotationPublicReplyResult.Recorded, await new QuotationPublicReplyService(db,f.Time).ReplyAsync(token,new() { Decision="ACCEPTED" },default));
  Contract Make(int version) => new() {
   ContractNumber = "TEST-" + Guid.NewGuid().ToString("N"), RequestId=f.RequestId, QuotationId=draft.Quotation.Id,
   VersionNumber=version, CustomerSnapshot=JsonDocument.Parse("{\"fixture\":true}"), TotalAmount=100m,
   DepositPercentage=30m,DepositAmount=30m,RemainingAmount=70m
  };
  var first=Make(1); var second=Make(2); db.Contracts.AddRange(first,second); await db.SaveChangesAsync();
  return (f,first,second);
 }
 [Log25PostgreSqlWriteFact]
 public async Task Multiple_versions_preserve_quote_and_missing_current_requires_review()
 {
  var (f,a,b)=await Setup(); await using var db=await f.Db();
  Assert.NotEqual(a.Id,b.Id); Assert.Equal(a.QuotationId,b.QuotationId);
  Assert.Equal(CurrentContractState.NeedsReview,(await new CurrentContractReader(db).ReadAsync(f.RequestId,default)).State);
  db.CurrentContractRecords.Add(new() { RequestId=f.RequestId,ContractId=a.Id }); await db.SaveChangesAsync();
  Assert.Equal(a.Id,(await new CurrentContractReader(db).ReadAsync(f.RequestId,default)).ContractId);
 }
 [Log25PostgreSqlWriteFact]
 public async Task Concurrent_current_inserts_allow_only_one_pointer()
 {
  var (f,a,b)=await Setup();
  async Task<bool> Insert(long id) {
   await using var db=await f.Db(); db.CurrentContractRecords.Add(new() { RequestId=f.RequestId,ContractId=id });
   try { await db.SaveChangesAsync(); return true; } catch(DbUpdateException) { return false; }
  }
  var results=await Task.WhenAll(Insert(a.Id),Insert(b.Id)); Assert.Single(results, x=>x);
  await using var check=await f.Db(); Assert.Equal(1,await check.CurrentContractRecords.CountAsync(x=>x.RequestId==f.RequestId));
 }
 [Log25PostgreSqlWriteFact]
 public async Task Frozen_snapshot_and_document_files_reject_changes_and_wrong_version_links()
 {
  var (f,a,b)=await Setup(); await using var db=await f.Db();
  db.ContractSnapshotRecords.Add(new() { ContractId=a.Id,SchemaVersion=1,Payload=JsonDocument.Parse("{\"fixture\":true}"),FrozenAt=f.Time.GetUtcNow(),FrozenBy=f.Actor });
  var set=new ContractDocumentSet { ContractId=a.Id,Purpose="SIGNED_EVIDENCE",CreatedAt=f.Time.GetUtcNow(),CreatedBy=f.Actor };
  db.ContractDocumentSetRecords.Add(set);await db.SaveChangesAsync();
  var file=new ContractDocumentFile { Position=1, ContractId=a.Id,SetId=set.Id,StorageKey="TEST-"+Guid.NewGuid(),OriginalName="synthetic.pdf",ContentType="application/pdf",ByteLength=1,Sha256=new string('a',64),UploadedAt=f.Time.GetUtcNow(),UploadedBy=f.Actor };
  db.ContractDocumentFileRecords.Add(file);await db.SaveChangesAsync();
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_sets SET frozen_at={f.Time.GetUtcNow()},frozen_by={f.Actor} WHERE id={set.Id}");
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.contract_document_files WHERE id={file.Id}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_snapshots SET schema_version=2 WHERE contract_id={a.Id}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_sets SET frozen_at=NULL,frozen_by=NULL WHERE id={set.Id}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_files SET contract_id={b.Id} WHERE id={file.Id}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.contract_snapshots WHERE contract_id={a.Id}"));
  var wrong=new ContractDocumentFile { Position=2, ContractId=b.Id,SetId=set.Id,StorageKey="TEST-"+Guid.NewGuid(),OriginalName="synthetic.pdf",ContentType="application/pdf",ByteLength=1,Sha256=new string('b',64),UploadedAt=f.Time.GetUtcNow(),UploadedBy=f.Actor };
  db.ContractDocumentFileRecords.Add(wrong); await Assert.ThrowsAsync<DbUpdateException>(()=>db.SaveChangesAsync());
 }
 [Log25PostgreSqlWriteFact]
 public async Task Current_cannot_point_to_another_request_contract()
 {
  var (f,a,b)=await Setup(); var other=await QuotationPostgreSqlFixture.Create();
  await using var db=await f.Db(); db.CurrentContractRecords.Add(new() { RequestId=other.RequestId,ContractId=a.Id });
  await Assert.ThrowsAsync<DbUpdateException>(()=>db.SaveChangesAsync());
 }
 [Log25PostgreSqlWriteFact]
 public async Task Signing_and_export_metadata_require_frozen_correct_purpose_and_signing_time()
 {
  var (f,a,b)=await Setup(); await using var db=await f.Db();
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION' WHERE contract_id={a.Id}");
  db.CurrentContractRecords.Add(new() { RequestId=f.RequestId,ContractId=a.Id }); await db.SaveChangesAsync();
  var set=new ContractDocumentSet { ContractId=a.Id,Purpose="SIGNED_EVIDENCE",CreatedAt=f.Time.GetUtcNow(),CreatedBy=f.Actor };
  db.ContractDocumentSetRecords.Add(set); await db.SaveChangesAsync();
  db.ContractDocumentFileRecords.Add(new() { Position=1, ContractId=a.Id,SetId=set.Id,StorageKey="TEST-"+Guid.NewGuid(),OriginalName="synthetic.pdf",ContentType="application/pdf",ByteLength=1,Sha256=new string('c',64),UploadedAt=f.Time.GetUtcNow(),UploadedBy=f.Actor });
  await db.SaveChangesAsync(); var file=await db.ContractDocumentFileRecords.SingleAsync(x=>x.SetId==set.Id);
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},{set.Id},{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)"));
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_sets SET frozen_at={f.Time.GetUtcNow()},frozen_by={f.Actor} WHERE id={set.Id}");
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},{set.Id},{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)"));
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}");
  await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},{set.Id},{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)");
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.contract_signing_records WHERE contract_id={a.Id}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_pdf_exports(contract_id,document_file_id,exported_by,exported_at) VALUES ({a.Id},{file.Id},{f.Actor},{f.Time.GetUtcNow()})"));
 }
 [Log25PostgreSqlWriteFact]
 public async Task Active_contract_requires_current_and_cannot_be_hidden_by_new_draft_pointer()
 {
  var (f,a,b)=await Setup(); await using var db=await f.Db();
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='ACTIVE',accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}"));
  db.CurrentContractRecords.Add(new() { RequestId=f.RequestId,ContractId=a.Id }); await db.SaveChangesAsync();
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='ACTIVE',accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}"));
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}");
  var evidence=new ContractDocumentSet { ContractId=a.Id,Purpose="SIGNED_EVIDENCE",CreatedAt=f.Time.GetUtcNow(),CreatedBy=f.Actor };
  db.ContractDocumentSetRecords.Add(evidence); await db.SaveChangesAsync();
  db.ContractDocumentFileRecords.Add(new() { Position=1,ContractId=a.Id,SetId=evidence.Id,StorageKey="TEST-"+Guid.NewGuid(),OriginalName="synthetic.pdf",ContentType="application/pdf",ByteLength=1,Sha256=new string('d',64),UploadedAt=f.Time.GetUtcNow(),UploadedBy=f.Actor });
  await db.SaveChangesAsync();
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contract_document_sets SET frozen_at={f.Time.GetUtcNow()},frozen_by={f.Actor} WHERE id={evidence.Id}");
  await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES ({a.Id},{evidence.Id},{f.Actor},{f.Time.GetUtcNow()},{f.Time.GetUtcNow()},TRUE)");
  await using(var activate=await db.Database.BeginTransactionAsync()) {
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='ACTIVE',accepted_at={f.Time.GetUtcNow()} WHERE contract_id={a.Id}");
   await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.contract_email_jobs(contract_id,protected_payload,available_at,created_at) VALUES ({a.Id},'SYNTHETIC-NOT-AN-EMAIL',{f.Time.GetUtcNow()},{f.Time.GetUtcNow()})");
   await activate.CommitAsync();
  }
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.current_contracts SET contract_id={b.Id} WHERE request_id={f.RequestId}"));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.current_contracts WHERE request_id={f.RequestId}"));
 }

 [Log25PostgreSqlWriteFact]
 public async Task Price_revision_withdrawal_and_new_quote_commit_or_rollback_together()
 {
  var (f,a,b)=await Setup();
  await using(var seed=await f.Db()) {
   await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION' WHERE contract_id={a.Id}");
   seed.CurrentContractRecords.Add(new() { RequestId=f.RequestId,ContractId=a.Id }); await seed.SaveChangesAsync();
  }
  await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ValidationException>(()=>f.CreateDraft());
  await using(var db=await f.Db()) {
   var version=await db.Contracts.Where(c=>c.Id==a.Id).Select(c=>c.RowVersion).SingleAsync();
   await using var tx=await db.Database.BeginTransactionAsync();
   await new ContractPriceRevisionGuard(db,f.Time).WithdrawPendingAsync(f.RequestId,a.Id,version,f.Actor,default);
   await new QuotationDraftService(db,new QuotationReadService(db),f.Time).CreateAsync(f.Input());
   await tx.RollbackAsync();
  }
  await using(var db=await f.Db()) {
   var old=await db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==a.Id); Assert.Equal(ContractStatus.PendingConfirmation,old.Status);
   await using var tx=await db.Database.BeginTransactionAsync();
   await new ContractPriceRevisionGuard(db,f.Time).WithdrawPendingAsync(f.RequestId,a.Id,old.RowVersion,f.Actor,default);
   var revision=await new QuotationDraftService(db,new QuotationReadService(db),f.Time).CreateAsync(f.Input());
   await tx.CommitAsync(); Assert.Equal("Draft",revision.Quotation.Status);
  }
  await using var check=await f.Db();
  Assert.Equal(ContractStatus.Superseded,(await check.Contracts.SingleAsync(c=>c.Id==a.Id)).Status);
  Assert.False(ContractLifecycleRules.CanRecordSigning(await check.Contracts.SingleAsync(c=>c.Id==a.Id),a.Id));
  Assert.Equal(QuotationStatus.Superseded,(await check.Quotations.SingleAsync(q=>q.Id==a.QuotationId)).Status);
 }

}
