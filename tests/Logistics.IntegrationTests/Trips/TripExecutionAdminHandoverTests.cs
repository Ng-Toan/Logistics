using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Trips;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Net.Http.Json;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private static async Task<long> AdminFailedCargo(ReturnSourceFixture f,bool driverPending=false)
    {
        var (trip,report)=await FailureTrip(f);await FulfillmentRun(f,trip,7,finishWork:false);
        var check=await FailureOps(f).FailureCheckAsync(trip,default);
        await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        if(driverPending)await f.CommandAsync(trip,"company-arrive");return trip;
    }
    private static AdminHandoverInput AdminInput(ExecutionProgress p)=>new(p.RowVersion,Guid.NewGuid(),
        p.Stops.SelectMany(s=>s.Cargo).GroupBy(c=>c.Id).Select(g=>g.First()).Where(c=>c.CollectedQuantity>c.DeliveredQuantity)
        .Select(c=>new CargoActual(c.Id,c.CollectedQuantity-c.DeliveredQuantity,0,"Actual company receipt")).ToArray(),"Company received cargo while Driver cannot operate");

    [Log31Fact]
    public async Task AdminHandoverInactiveDriverUsesExistingPendingAndWarehouseConfirmationWithoutLocatingDriver()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        using var app=new TripExecutionApiFactory(storageRoot:storage.Root);using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        var p=await service.ReadAsync(f.Admin,trip,default);var original=p.Handover!.Id;
        await f.Sql($"UPDATE drivers SET employment_status='ON_LEAVE' WHERE driver_id={f.Driver}; UPDATE accounts SET status='LOCKED' WHERE account_id={f.DriverAccount}");
        var prepare=AdminInput(p);
        p=await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,prepare,default);
        Assert.Equal(original,p.Handover!.Id);Assert.Equal("ADMIN",p.Handover.RecordedSource);
        Assert.Equal(original,(await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,prepare,default)).Handover!.Id);
        using var form=new MultipartFormDataContent();var content=new ByteArrayContent(IncidentPng());content.Headers.ContentType=new("image/png");form.Add(content,"file","receipt.png");
        var response=await http.PostAsync($"/api/trip-execution/{trip}/admin-evidence",form);Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var file=(await response.Content.ReadFromJsonAsync<ExecutionFile>())!;
        Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==file.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        var record=AdminInput(p);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Reason=" "},default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Items=[record.Items.Single() with{CargoLotId=long.MaxValue}]},default));
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{RowVersion=p.RowVersion-1},default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Items=[record.Items.Single() with{Quantity=4}]},default));
        p=await service.CommandAsync(f.Admin,trip,"admin-handover",null,record,default);
        Assert.Equal("Failed",p.Status);Assert.Null(p.WorkCompletedAt);Assert.Equal(f.Admin,p.Handover!.RecordedByAccountId);
        Assert.NotNull(p.Handover.RecordedByName);Assert.NotNull(p.Handover.RecordedAt);Assert.Equal(record.Reason,p.Handover.RecordedReason);
        Assert.Equal(3,Assert.Single(p.Handover.Items).WeightKg);
        Assert.Equal(p.RowVersion,(await service.CommandAsync(f.Admin,trip,"admin-handover",null,record,default)).RowVersion);
        await Assert.ThrowsAsync<ConflictException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(3),default));Assert.Single(Directory.GetFiles(storage.Root));
        Assert.Equal(0,Assert.Single(await FailureOps(f).SourcesAsync(default)).AvailableQuantity);
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        Assert.False(await f.Db.Database.SqlQuery<bool>($"SELECT public.log39_driver_departure_ready({f.Driver},0) AS \"Value\"").SingleAsync());
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.ReadAsync(f.DriverAccount,trip,default));
        await f.Sql($"UPDATE accounts SET status='ACTIVE' WHERE account_id={f.DriverAccount}");
        var read=await service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("ADMIN",read.Handover!.RecordedSource);Assert.False(read.CanHandover);
        p=await service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover.Items),default);
        Assert.Equal(3,Assert.Single(await FailureOps(f).SourcesAsync(default)).AvailableQuantity);
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        await f.Sql($"UPDATE drivers SET employment_status='ACTIVE' WHERE driver_id={f.Driver}");
        read=await service.ReadAsync(f.DriverAccount,trip,default);Assert.True(read.DepotReturn!.CanConfirm);Assert.Null(read.DepotReturn.ReturnedAt);
        await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(read.RowVersion,Guid.NewGuid()),default);
        Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).CompletedAt);
        await MaintenanceDriver(f);var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,3);await CloseOperationally(f,child.Trip);
        var root=await Progress(f,await RequestFor(f,trip));Assert.True(root.TransportCompleted);Assert.True(root.CanAssessFinalCollection);Assert.Equal("COMPLETED",root.RootStatus);
        await MaintenanceHttpAgreement(f,http,root.RootRequestId!.Value,"COMPLETED");
        // Same signed-root/payment guard as LOG-34: the supplement has no independent payment.
        await f.Sql($"INSERT INTO payment_transactions(contract_id,purpose,provider,status,expected_amount,paid_amount,paid_at,amount_comparison_status,confirmed_by_account_id,command_id) VALUES ({root.CurrentContractId},'FINAL_PAYMENT','MANUAL','SUCCESS',50,50,now(),'EXACT',{f.Admin},'{Guid.NewGuid()}')");
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await new RequestFulfillmentService(f.Db,f.Clock).CloseAfterPaymentAsync(root.RootRequestId.Value,root.RootRowVersion,root.Basis,f.Admin,default);
            await tx.CommitAsync();
        }
        var closed=await Progress(f,root.RootRequestId.Value);Assert.Equal("CLOSED",closed.RootStatus);Assert.Equal("Completed",closed.ExecutionProgressCode);Assert.True(closed.CurrentContractActive);
        var failed=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);Assert.Equal(TripStatus.Failed,failed.Status);Assert.Null(failed.WorkCompletedAt);Assert.Null(failed.CompletedAt);
    }

    [Log31Fact]
    public async Task AdminHandoverRejectsWrongRoleStateEmptyCargoAndUnsupportedOrdinaryOperations()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f);
        var p=await f.Service.ReadAsync(f.Admin,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.DriverAccount,trip,"admin-company-arrive",null,AdminInput(p),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.Admin,trip,"company-arrive",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        using var app=new TripExecutionApiFactory();using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.DriverAccount));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-execution/{trip}/admin-company-arrive",AdminInput(p))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/trip-operations/redeliveries")).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-execution/{trip}/start",new ExecutionCommand(p.RowVersion,Guid.NewGuid()))).StatusCode);
        var check=await FailureOps(f).FailureCheckAsync(trip,default);await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        p=await f.Service.ReadAsync(f.Admin,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
        Assert.Empty(await f.Db.ReturnHandovers.ToArrayAsync());Assert.Empty(await f.Db.ReturnHandoverItems.ToArrayAsync());
    }

    [Log31Fact]
    public async Task AdminAndDriverConcurrentHandoverProduceOneReceiptAndOneRecordingAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);var p=await service.ReadAsync(f.Admin,trip,default);
        await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);
        var admin=AdminInput(p);var driver=new HandoverInput(p.RowVersion,Guid.NewGuid(),admin.Items);
        async Task<Exception?> Run(bool isAdmin)
        {
            await using var db=UploadDb();var s=new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes);
            return await Record.ExceptionAsync(()=>s.CommandAsync(isAdmin?f.Admin:f.DriverAccount,trip,isAdmin?"admin-handover":"handover",null,isAdmin?(object)admin:driver,default));
        }
        var results=await Task.WhenAll(Run(true),Run(false));Assert.Single(results,e=>e==null);Assert.IsType<ConflictException>(Assert.Single(results,e=>e!=null));
        p=await service.ReadAsync(f.Admin,trip,default);Assert.Equal(3,Assert.Single(p.Handover!.Items).Quantity);
        Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&(a.Action=="EXECUTION_ADMIN_HANDOVER"||a.Action=="EXECUTION_HANDOVER")));
        Assert.Equal(p.Handover.RecordedSource=="DRIVER",await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default)!=null);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoFailureCancellationAndLostCommitPreserveOwnedFilesAndAttribution()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        var first=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);var prior=Assert.Single(Directory.GetFiles(storage.Root));
        foreach(var cancel in new[]{false,true})
        {
            await using var db=UploadDb(new UploadFailure(storage.Root,cancel));var failing=new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes);
            if(cancel)await Assert.ThrowsAsync<OperationCanceledException>(()=>failing.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(1),default));
            else await Assert.ThrowsAsync<InvalidOperationException>(()=>failing.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(1),default));
            Assert.Equal(prior,Assert.Single(Directory.GetFiles(storage.Root)));Assert.Equal(1,await f.Db.Attachments.CountAsync(a=>a.EntityType==AttachmentEntityType.ReturnHandover));
        }
        await using(var db=UploadDb(new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<IOException>(()=>new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes).UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(2),default));
        Assert.Equal(2,Directory.GetFiles(storage.Root).Length);
        var retry=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(2),default);
        Assert.Equal(2,Directory.GetFiles(storage.Root).Length);Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==retry.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        Assert.Equal(IncidentPng(),(await service.DownloadAsync(f.DriverAccount,trip,first.Id,default)).Bytes);
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoLimitsAndConcurrentDuplicateCreateNoUnusedFiles()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        async Task<ExecutionFile> Upload(int variant)
        {await using var db=UploadDb();return await new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes).UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(variant),default);}
        var pair=await Task.WhenAll(Upload(1),Upload(1));Assert.Equal(pair[0].Id,pair[1].Id);Assert.Single(Directory.GetFiles(storage.Root));
        for(var i=2;i<=10;i++)await Upload(i);
        await Assert.ThrowsAsync<BadRequestException>(()=>Upload(11));Assert.Equal(10,Directory.GetFiles(storage.Root).Length);
        Assert.Equal(10,await f.Db.Attachments.CountAsync(a=>a.EntityType==AttachmentEntityType.ReturnHandover));
        Assert.Equal(pair[0].Id,(await Upload(1)).Id);
    }

    [Log31Fact]
    public async Task RootScopePaginatesBeforeFilteringAndRedeliveryHistorySurvivesConsumedAndCancelledSources()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f);var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        var s=Assert.Single(await ops.SourcesAsync(default));
        CreateRedelivery Input(decimal q)=>new(Guid.NewGuid(),s.RequestId,[new(s.ItemId,s.RowVersion,q,q,SourceKind:"Uncollected")],PickupContactName:"Original",PickupContactPhone:"0901234567",ConfirmOriginalStock:true);
        var canceled=await ops.CreateAsync(Input(5),f.Admin,default);await ops.CancelAsync(canceled.RequestId,new(canceled.RowVersion,Guid.NewGuid(),"Historical draft"),f.Admin,default);
        var draft=await ops.CreateAsync(Input(10),f.Admin,default);Assert.Equal(0,Assert.Single(await ops.SourcesAsync(default)).AvailableQuantity);
        var read=new TransportRequestReadService(f.Db,f.Clock);
        var roots=await f.Db.TransportRequests.AsNoTracking().Where(r=>r.DeletedAt==null&&r.RequestType==TransportRequestType.Normal&&r.ParentRequestId==null).OrderByDescending(r=>r.CreatedAt).ThenByDescending(r=>r.Id).Select(r=>r.Id).ToArrayAsync();
        var seen=new List<long>();for(var page=1;page<=roots.Length;page++)
        {var result=await read.GetPageAsync(new(){Scope="Roots",Page=page,PageSize=1});Assert.Equal(roots.Length,result.TotalCount);Assert.Equal("Normal",Assert.Single(result.Items).RequestType);seen.Add(result.Items[0].Id);}
        Assert.Equal(roots,seen);
        Assert.Equal(0,(await read.GetPageAsync(new(){Scope="Roots",Search=draft.RequestCode})).TotalCount);
        Assert.Equal(draft.RequestId,Assert.Single((await read.GetPageAsync(new(){Search=draft.RequestCode})).Items).Id);
        Assert.Equal(2,(await read.GetPageAsync(new(){Scope="Redeliveries"})).TotalCount);
        Assert.Equal(0,(await read.GetPageAsync(new(){Scope="Roots",Status="Cancelled"})).TotalCount);
        var records=await ops.RecordsAsync(default);Assert.Equal(2,records.Count);Assert.Contains(records,r=>r.RequestId==canceled.RequestId&&r.Status=="Cancelled");
        Assert.All(records,r=>{Assert.Equal(s.RequestId,r.ParentRequestId);Assert.Equal(s.RequestId,r.RootRequestId);Assert.NotNull(r.RootRequestCode);});
        var detail=await read.GetByIdAsync(draft.RequestId);Assert.Equal(s.RequestId,detail.Request.Fulfillment!.RootRequestId);
        Assert.Equal("Redelivery",detail.Request.RequestType);
        await Assert.ThrowsAsync<BadRequestException>(()=>read.GetPageAsync(new(){Scope="invalid"}));
    }

    [Log31Fact]
    public async Task AdminHandoverMigrationFreshUpgradeRerunPreservesEarlierJournal()
    {
        await using(var f=await ReturnSourceFixture.CreateAsync(beforeAdminHandover:true))
        {
            var trip=await AdminFailedCargo(f,true);var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'legacy.png','image/png',1,repeat('a',64),'legacy-receipt',{f.DriverAccount})");
            await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),AdminInput(p).Items),default);
            var before=(string)(await new Npgsql.NpgsqlCommand($"SELECT to_jsonb(h)::text FROM return_handovers h WHERE trip_id={trip}",f.Connection).ExecuteScalarAsync())!;
            await f.ApplyAsync(new Logistics.Infrastructure.Persistence.Migrations.MigrationCatalog().Scripts.Single(s=>s.Name=="20261216_090002_LOG_39_admin_failed_handover.sql"));
            var after=(string)(await new Npgsql.NpgsqlCommand($"SELECT (to_jsonb(h)-'recorded_source'-'recorded_by_account_id'-'recorded_reason'-'recorded_at')::text FROM return_handovers h WHERE trip_id={trip}",f.Connection).ExecuteScalarAsync())!;
            Assert.Equal(before,after);p=await f.Service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("DRIVER",p.Handover!.RecordedSource);Assert.Null(p.Handover.RecordedByAccountId);
            Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        }
        await VerifyForward("20261216_090002_LOG_39_admin_failed_handover.sql");
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoTotalBytesAndInvalidContentRejectBeforeCreatingFiles()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        foreach(var (variant,length) in new[]{(1,4_000_000),(2,4_000_000),(3,2_000_000)})await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(variant,length),default);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(4,1_000_000),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(5,5_000_001),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",[1,2,3],default));
        Assert.Equal(3,Directory.GetFiles(storage.Root).Length);Assert.Equal(10_000_000,await f.Db.Attachments.Where(a=>a.EntityType==AttachmentEntityType.ReturnHandover).SumAsync(a=>a.FileSizeBytes));
    }

    [Log31Fact]
    public async Task AdminPendingRequiresDriversOwnArrivalBeforeDriverHandoverCanBecomeLocationEvidence()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);var p=await service.ReadAsync(f.Admin,trip,default);
        p=await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default);var id=p.Handover!.Id;
        var file=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);
        var input=new HandoverInput(p.RowVersion,Guid.NewGuid(),AdminInput(p).Items);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"handover",null,input,default));
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        p=await service.CommandAsync(f.DriverAccount,trip,"company-arrive",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        Assert.Equal(id,p.Handover!.Id);Assert.Equal("DRIVER",p.Handover.RecordedSource);
        p=await service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),input.Items),default);
        Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==file.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_ADMIN_COMPANY_ARRIVE"));
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_COMPANY_ARRIVE"));
    }
}
