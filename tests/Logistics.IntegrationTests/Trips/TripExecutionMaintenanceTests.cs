using System.Text.Json;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Contracts;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Logistics.Contracts.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public Task FinalPaymentMigrationBootstrapsAndUpgradesWithoutChangingJournal() => VerifyForward("20261208_120000_LOG_34_final_payment.sql");

    [Log31Fact]
    public Task FulfillmentMaintenanceMigrationRunnerBootstrapsAndUpgradesAiHistoryWithoutChangingJournal() => VerifyForward("20261206_175907_LOG_33_fulfillment_maintenance.sql");

    private async Task VerifyForward(string migrationName)
    {
        await using var target=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        var catalog=new MigrationCatalog();
        var forward=Assert.Single(catalog.Scripts,s=>s.Name==migrationName);
        var prefix=catalog.Scripts.TakeWhile(s=>s.Name!=forward.Name).ToArray();
        var remaining=catalog.Scripts.Skip(prefix.Length).Select(s=>s.Name).ToArray();
        Assert.Equal(forward.Name,remaining[0]);
        var names=catalog.Scripts.Select(s=>s.Name).ToArray();
        Assert.Contains("20261208_185244_LOG_35_incident_reporting.sql",names);
        Assert.True(Array.IndexOf(names,"20261208_120000_LOG_34_final_payment.sql")
            < Array.IndexOf(names,"20261208_185244_LOG_35_incident_reporting.sql"));
        try
        {
            foreach(var upgrade in new[]{false,true})
            {
                // Same verified disposable target and schema reset as the other LOG-31 fixtures.
                // DROP DATABASE would wait for unrelated cluster-wide checkpoints during cleanup.
                Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",target).ExecuteScalarAsync());
                await new NpgsqlCommand("DROP SCHEMA IF EXISTS logistics_migrations CASCADE; DROP SCHEMA public CASCADE; CREATE SCHEMA public",target).ExecuteNonQueryAsync();
                var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
                    ["ConnectionStrings:DefaultConnection"]=Connection,["Migrations:ExpectedDatabase"]="test_log31_execution"}).Build();
                var old=new MigrationCatalog(prefix,catalog.ExpectedLegacySchemaHash);
                var initial=new DatabaseMigrationRunner(upgrade?old:catalog);initial.Run(config,MigrationOperation.Bootstrap);
                // Retain real AI history across the forward upgrade, not only empty tables.
                var conversation=Guid.NewGuid();var turn=Guid.NewGuid();
                await new NpgsqlCommand($"""
                    INSERT INTO accounts(username,password_hash,role,status,must_change_password)
                    VALUES ('maintenance-ai',repeat('x',60),'ADMIN','ACTIVE',false);
                    INSERT INTO ai_conversations(id,admin_id,title,version,created_at,updated_at)
                    SELECT '{conversation}',account_id,'Preserved AI history',1,now(),now() FROM accounts WHERE username='maintenance-ai';
                    INSERT INTO ai_turns(id,conversation_id,client_message_id,sequence,user_text,answer,status,invocations,created_at)
                    VALUES ('{turn}','{conversation}',gen_random_uuid(),1,'Fixture question','Fixture answer','Completed','[]',now());
                    """,target).ExecuteNonQueryAsync();
                async Task<string> AiHistory()=>(string)(await new NpgsqlCommand("SELECT jsonb_build_object('conversations',(SELECT jsonb_agg(to_jsonb(c) ORDER BY id) FROM ai_conversations c),'turns',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM ai_turns t))::text",target).ExecuteScalarAsync())!;
                var aiBefore=await AiHistory();
                var legacy=await TripExecutionSeed.CreateAsync(target);
                async Task<string> FinancialHistory()=>(string)(await new NpgsqlCommand($"""
                    SELECT jsonb_build_object('contracts',
                      (SELECT jsonb_agg(to_jsonb(c) ORDER BY contract_id) FROM contracts c WHERE request_id={legacy.Request}),
                      'payments',(SELECT jsonb_agg(jsonb_build_object('id',p.payment_transaction_id,'contract',p.contract_id,
                        'purpose',p.purpose,'provider',p.provider,'status',p.status,'expected',p.expected_amount,
                        'paid',p.paid_amount,'reference',p.provider_reference,'paidAt',p.paid_at) ORDER BY p.payment_transaction_id)
                        FROM payment_transactions p JOIN contracts c USING(contract_id) WHERE c.request_id={legacy.Request}))::text
                    """,target).ExecuteScalarAsync())!;
                var financialBefore=await FinancialHistory();
                async Task<string> Journal(int count)=>(string)(await new NpgsqlCommand($"SELECT jsonb_agg(to_jsonb(h) ORDER BY ordinal)::text FROM logistics_migrations.history h WHERE ordinal<{count}",target).ExecuteScalarAsync())!;
                var priorCount=upgrade?old.Scripts.Count:catalog.Scripts.Count;var prior=await Journal(priorCount);
                var runner=new DatabaseMigrationRunner(catalog);
                Assert.Equal(upgrade?remaining:Array.Empty<string>(),runner.Run(config,MigrationOperation.Status).Pending);
                runner.Run(config,MigrationOperation.Migrate);var status=runner.Run(config,MigrationOperation.Status);
                Assert.Equal("Managed",status.State);Assert.Empty(status.Pending);Assert.Equal(prior,await Journal(priorCount));
                await using(var journal=new NpgsqlCommand("SELECT script_name,sha256 FROM logistics_migrations.history ORDER BY ordinal",target))
                await using(var rows=await journal.ExecuteReaderAsync())
                {
                    foreach(var script in catalog.Scripts)
                    {
                        Assert.True(await rows.ReadAsync());Assert.Equal(script.Name,rows.GetString(0));Assert.Equal(script.Sha256,rows.GetString(1));
                    }
                    Assert.False(await rows.ReadAsync());
                }
                var complete=await Journal(catalog.Scripts.Count);runner.Run(config,MigrationOperation.Migrate);Assert.Equal(complete,await Journal(catalog.Scripts.Count));
                Assert.Equal(true,await new NpgsqlCommand("SELECT to_regclass('public.final_payment_emails') IS NOT NULL AND to_regclass('public.uq_final_pending') IS NOT NULL AND EXISTS(SELECT FROM information_schema.columns WHERE table_schema='public' AND table_name='payment_transactions' AND column_name='confirmed_by_account_id')",target).ExecuteScalarAsync());
                Assert.Equal(aiBefore,await AiHistory());
                Assert.Equal(financialBefore,await FinancialHistory());
                Assert.Equal(2L,await new NpgsqlCommand("SELECT count(*) FROM pg_constraint WHERE conrelid='public.payment_transactions'::regclass AND conname IN ('payment_transactions_confirmed_by_account_id_fkey','payment_transactions_collection_requested_by_fkey') AND contype='f' AND confdeltype='a'",target).ExecuteScalarAsync());
                Assert.Equal(true,await new NpgsqlCommand("""
                    SELECT to_regprocedure('public.log33_fulfillment_expected_status(jsonb,boolean)') IS NOT NULL
                    AND to_regclass('public.ai_conversation_cards') IS NOT NULL
                    AND to_regclass('public.ai_proposals') IS NOT NULL AND to_regclass('public.ai_draft_commands') IS NOT NULL
                    AND to_regclass('public.incident_updates') IS NOT NULL
                    AND EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='incidents' AND column_name='creation_request_id')
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.incidents'::regclass AND NOT tgisinternal)
                    AND to_regclass('public.failed_trip_depot_arrivals') IS NOT NULL
                    AND to_regprocedure('public.log39_failed_endpoint(bigint,bigint)') IS NOT NULL
                    AND to_regprocedure('public.log39_empty_failed_trip(bigint,bigint)') IS NOT NULL
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.failed_trip_depot_arrivals'::regclass AND tgname='trg_log39_depot_arrival' AND NOT tgisinternal)
                    AND (SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name='return_handovers' AND column_name IN('recorded_source','recorded_by_account_id','recorded_reason','recorded_at'))=4
                    AND EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='public.return_handovers'::regclass AND conname='return_handovers_recorded_by_account_id_fkey' AND confdeltype='r')
                    AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='public.return_handovers'::regclass AND tgname='trg_log39_handover_recording' AND NOT tgisinternal)
                    """,target).ExecuteScalarAsync());
                output.WriteLine($"{forward.Name} {(upgrade?"Upgrade existing AI catalog":"Fresh bootstrap")}: Managed, Pending=[], ordered immutable journal/checksums, rerun unchanged; maintenance helper, AI data, LOG-34/35 retained; LOG-39 recovery table, endpoint and guards present.");
            }
        }
        finally{await new NpgsqlCommand("DROP SCHEMA IF EXISTS logistics_migrations CASCADE",target).ExecuteNonQueryAsync();}
    }

    private static async Task MaintenanceDriver(ReturnSourceFixture f)
    {
        var seed=await TripExecutionSeed.CreateAsync(f.Connection);f.DriverAccount=seed.DriverAccount;
        var vehicle=await f.Db.Drivers.AsNoTracking().Where(d=>d.Id==f.Driver).Select(d=>d.VehicleTypeId).SingleAsync();
        f.Driver=await f.Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES({seed.DriverAccount},{vehicle},'{seed.Code}-maintenance','Fixture driver','09{seed.DriverAccount:D8}','{seed.Code}-license','2031-01-01') RETURNING driver_id");
        var date=f.Day.ToOffset(TimeSpan.FromHours(7)).Date;
        await f.Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES({f.Schedule},{f.Driver},'SHIFT','MORNING','{date:yyyy-MM-dd}T06:00:00+07','{date:yyyy-MM-dd}T14:00:00+07')");
        f.Clock.Now=f.Day;
    }
    private static async Task<(long Request,long Trip)> MaintenanceHistory(ReturnSourceFixture f,string mode)
    {
        await MaintenanceDriver(f);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);
        f.Clock.Now=f.Day.AddHours(2);
        if(mode=="assigned")return(request,trip);
        if(mode=="started"){await f.CommandAsync(trip,"start");return(request,trip);}
        await FulfillmentRun(f,trip,mode=="partial"||mode=="supplement"?7:10,deliveredWeight:mode=="kg"?9:null,collectedWeight:mode=="kg"?9:null);
        await CloseOperationally(f,trip);
        if(mode=="supplement")
        {
            var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,2);await CloseOperationally(f,child.Trip);
            var last=await Supplement(f,child.Trip);await FulfillmentRun(f,last.Trip,1);await CloseOperationally(f,last.Trip);
        }
        return(request,trip);
    }
    private static async Task MaintenanceUpgrade(ReturnSourceFixture f,string first="service_fulfillment")
    {
        foreach(var script in new MigrationCatalog().Scripts.SkipWhile(s=>!s.Name.Contains(first)))await f.ApplyAsync(script);
        f.Db.ChangeTracker.Clear();
    }
    private static async Task<FulfillmentMaintenancePlan> MaintenancePlan(ReturnSourceFixture f,int size=100)
    {
        var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);var rows=new List<FulfillmentMaintenanceFamily>();long cursor=0;
        do{var page=await service.PreviewAsync(f.Admin,cursor,size);rows.AddRange(page.Families);if(page.NextAfterId is not {} next)break;cursor=next;}while(true);
        return new(1,Guid.NewGuid(),"test_log31_execution",f.Admin,f.Clock.GetUtcNow(),rows);
    }
    private static async Task<(long Id,string Status,long RowVersion)[]> MaintenanceStored(ReturnSourceFixture f)=>
        (await f.Db.TransportRequests.AsNoTracking().OrderBy(r=>r.Id).Select(r=>new{r.Id,r.Status,r.RowVersion}).ToArrayAsync()).Select(r=>(r.Id,r.Status.ToString(),r.RowVersion)).ToArray();

    private static async Task MaintenanceHttpAgreement(ReturnSourceFixture f,HttpClient http,long root,string expected)
    {
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();
        var progress=(await http.GetFromJsonAsync<RequestFulfillment>($"/api/transport-requests/{root}/fulfillment"))!;
        var requests=(await http.GetFromJsonAsync<TransportRequestPageResponse>("/api/transport-requests?page=1&pageSize=100"))!;
        var request=requests.Items.Single(r=>r.Id==root);
        var requestDetail=(await http.GetFromJsonAsync<TransportRequestDetailResponse>($"/api/transport-requests/{root}"))!;
        var contracts=(await http.GetFromJsonAsync<ContractPage>("/api/contracts?page=1&pageSize=100"))!;
        var contract=contracts.Items.Single(c=>c.RequestId==root);
        var contractDetail=(await http.GetFromJsonAsync<ContractDetail>($"/api/contracts/{contract.Id}"))!;
        var requestStatus=expected switch{"DISPATCHED"=>"Dispatched","IN_PROGRESS"=>"InProgress","COMPLETED"=>"Completed",_=>expected};
        Assert.Equal(requestStatus,request.Status);Assert.Equal(requestStatus,requestDetail.Request.Status);
        foreach(var value in new[]{request.Fulfillment,requestDetail.Request.Fulfillment,contract.Fulfillment,contractDetail.Contract.Fulfillment})
        {Assert.NotNull(value);Assert.Equal(expected,value.RootStatus);Assert.Equal(progress.Basis,value.Basis);Assert.Equal(progress.ExecutionProgressCode,value.ExecutionProgressCode);}
        var ai=System.Text.Json.JsonSerializer.SerializeToElement(
            Logistics.Infrastructure.AiAssistant.AiAssistantService.RequestContext(requestDetail),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).GetProperty("fulfillment");
        Assert.Equal(progress.Basis,ai.GetProperty("basis").GetString());
        Assert.Equal(progress.ExecutionProgressCode,ai.GetProperty("executionProgressCode").GetString());
        Assert.Equal("ACTIVE",contract.Status);
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());
    }

    [Log31Fact]
    public async Task FulfillmentLiveCommandsKeepAllHttpReadsConsistentWithoutMaintenanceOrGetWrites()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        await MaintenanceHttpAgreement(f,http,root,"DISPATCHED");
        f.Clock.Now=f.Day.AddHours(2);await f.CommandAsync(trip,"start");await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,3);await MaintenanceHttpAgreement(f,http,root,"IN_PROGRESS");
        await CloseOperationally(f,child.Trip);await MaintenanceHttpAgreement(f,http,root,"COMPLETED");
        Assert.True((await f.Planning.ReadTripPlanAsync(trip,default)).IsCurrent);
    }

    [Log31Fact]
    public async Task FulfillmentDepotReturnCommandSyncsLegacyStateInItsTransactionWithoutClosingOutstandingWork()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        var work=await DeliverAllAsync(f,trip);await MaintenanceUpgrade(f);
        var tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==root);Assert.Equal(TransportRequestStatus.ReadyForDispatch,tracked.Status);
        var started=await f.Service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,new ExecutionCommand(work.RowVersion,Guid.NewGuid()),default);
        Assert.Equal(TransportRequestStatus.InProgress,(await f.Db.TransportRequests.SingleAsync(r=>r.Id==root)).Status);
        Assert.Equal("IN_PROGRESS",(await Progress(f,root)).RootStatus);
        f.Clock.Now=started.DepotReturn!.EstimatedAt!.Value.AddMinutes(1);
        await f.Service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
        Assert.Equal("IN_PROGRESS",(await Progress(f,root)).RootStatus); // Depot return does not replace Admin operational completion.
        await CloseOperationally(f,trip);Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceWaitsForRealRootLockThenRejectsChangedPreview()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);var target=await MaintenanceHistory(f,"full");await MaintenanceUpgrade(f);
        var plan=await MaintenancePlan(f);var settings=new NpgsqlConnectionStringBuilder(Connection){ApplicationName="maintenance-lock-"+Guid.NewGuid().ToString("N")};
        await using var connection=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        // The verified fixture endpoint is reused; application_name identifies only this controlled waiter.
        await new NpgsqlCommand($"SET application_name='{settings.ApplicationName}'",connection).ExecuteNonQueryAsync();
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).Options);
        await using var held=await f.Connection.BeginTransactionAsync();
        await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={target.Request} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
        var pending=new RequestFulfillmentMaintenanceService(db,f.Clock).ApplyAsync(plan,f.Admin,"Controlled concurrent update");
        try
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();var waiting=false;
            while(watch.Elapsed<TimeSpan.FromSeconds(3))
            {
                waiting=(bool)(await new NpgsqlCommand($"SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name='{settings.ApplicationName}' AND wait_event_type='Lock')",f.Connection,held).ExecuteScalarAsync())!;
                if(waiting)break;await Task.Delay(20);
            }
            Assert.True(waiting,"Maintenance must actually wait on the other transaction's root lock.");Assert.False(pending.IsCompleted);
            await new NpgsqlCommand($"UPDATE transport_requests SET updated_at=updated_at WHERE request_id={target.Request}",f.Connection,held).ExecuteNonQueryAsync();
        }
        finally{await held.CommitAsync();}
        var report=await pending.WaitAsync(TimeSpan.FromSeconds(10));Assert.Contains(report.Families,r=>r.RequestId==target.Request&&r.Outcome=="Conflict");
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,target.Request)).RootStatus);
        Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.Action=="REQUEST_FULFILLMENT_UPGRADED"));
    }

    [Log31Fact]
    public async Task FulfillmentMaintenancePreviewIsReadOnlyAndUpgradesHistoricalFamiliesWithoutClosingOrDuplicating()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var req21=await MaintenanceHistory(f,"full");var req20=await MaintenanceHistory(f,"full");var req18=await MaintenanceHistory(f,"supplement");
        var req16=await MaintenanceHistory(f,"kg");var assigned=await MaintenanceHistory(f,"assigned");
        var running=await MaintenanceHistory(f,"started");var partial=await MaintenanceHistory(f,"partial");
        Assert.All(await MaintenanceStored(f),r=>Assert.Equal("ReadyForDispatch",r.Status));
        await MaintenanceUpgrade(f);
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();var payments=await f.Db.PaymentTransactions.CountAsync();
        var plan=await MaintenancePlan(f,2);Assert.Equal(plan.Families.Count,plan.Families.Select(r=>r.RequestId).Distinct().Count());
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request})
        {
            var row=plan.Families.Single(r=>r.RequestId==id);Assert.Equal("B",row.Group);Assert.Contains(row.Changes,c=>c.RequestId==id&&c.After=="COMPLETED");
            var evidence=await Progress(f,id);Assert.True(evidence.TransportCompleted);Assert.Equal("Unknown",evidence.ExecutionProgressCode);Assert.False(evidence.CanAssessFinalCollection);
        }
        Assert.Contains(plan.Families.Single(r=>r.RequestId==assigned.Request).Changes,c=>c.After=="DISPATCHED");
        Assert.Contains(plan.Families.Single(r=>r.RequestId==running.Request).Changes,c=>c.After=="IN_PROGRESS");
        Assert.Contains(plan.Families.Single(r=>r.RequestId==partial.Request).Changes,c=>c.After=="IN_PROGRESS");
        var blocked=plan.Families.Single(r=>r.RequestId==req16.Request);Assert.Equal("C",blocked.Group);Assert.Contains("QuantityWeightEvidenceNeedsReview",blocked.Reasons);
        var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);var report=await service.ApplyAsync(plan,f.Admin,"Fixture one-time historical upgrade");
        Assert.Equal(6,report.Families.Count(r=>r.Outcome=="Applied"));Assert.Contains(report.Families,r=>r.RequestId==req16.Request&&r.Outcome=="Blocked");
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,req16.Request)).RootStatus);
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request})
        {var p=await Progress(f,id);Assert.Equal("COMPLETED",p.RootStatus);Assert.False(p.NeedsStatusReconciliation);Assert.Equal("Completed",p.ExecutionProgressCode);Assert.True(p.CanAssessFinalCollection);}
        Assert.Equal(10,Assert.Single((await Progress(f,req18.Request)).RootLines).DeliveredQuantity);
        Assert.Equal("IN_PROGRESS",(await Progress(f,partial.Request)).RootStatus);Assert.True((await Progress(f,partial.Request)).RootLines.Single().AtWarehouseQuantity>0);
        Assert.True((await f.Planning.ReadTripPlanAsync(req21.Trip,default)).IsCurrent);
        Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());Assert.DoesNotContain(await MaintenanceStored(f),r=>r.Status=="Closed");
        var after=await MaintenanceStored(f);var auditAfter=await f.Db.AuditLogs.CountAsync();
        var afterPlan=await MaintenancePlan(f,2);
        foreach(var id in new[]{req21.Request,req20.Request,req18.Request,assigned.Request,running.Request,partial.Request})
            Assert.Equal("A",afterPlan.Families.Single(r=>r.RequestId==id).Group);
        Assert.Equal("C",afterPlan.Families.Single(r=>r.RequestId==req16.Request).Group);
        Assert.DoesNotContain(afterPlan.Families,r=>r.Group=="B");Assert.Contains(plan.Families,r=>r.Group=="A");
        output.WriteLine($"Preview before A/B/C={plan.Families.Count(r=>r.Group=="A")}/{plan.Families.Count(r=>r.Group=="B")}/{plan.Families.Count(r=>r.Group=="C")}; after A/B/C={afterPlan.Families.Count(r=>r.Group=="A")}/{afterPlan.Families.Count(r=>r.Group=="B")}/{afterPlan.Families.Count(r=>r.Group=="C")}; no status/version/audit writes from either preview.");
        var replay=await service.ApplyAsync(plan,f.Admin,"Fixture replay");Assert.Equal(6,replay.Families.Count(r=>r.Outcome=="AlreadyApplied"));
        Assert.Equal(after,await MaintenanceStored(f));Assert.Equal(auditAfter,await f.Db.AuditLogs.CountAsync());
        output.WriteLine($"Synthetic aliases REQ000021={req21.Request}, REQ000020={req20.Request}, REQ000018={req18.Request} -> COMPLETED; REQ000016={req16.Request} stays blocked for quantity/kg; dispatch/started/partial map correctly; root+two supplements processed once; read-only preview, replay/audit/version/payment and plan invariants passed.");
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceRechecksBasisRollsBackFailedFamilyAndContinuesOtherFamilies()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);
        var fail=await MaintenanceHistory(f,"full");var stale=await MaintenanceHistory(f,"full");var valid=await MaintenanceHistory(f,"full");
        await MaintenanceUpgrade(f);var plan=await MaintenancePlan(f);var service=new RequestFulfillmentMaintenanceService(f.Db,f.Clock);
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.PreviewAsync(f.DriverAccount));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.ApplyAsync(plan,f.DriverAccount,"Unauthorized"));
        await f.Sql($"UPDATE transport_requests SET updated_at=updated_at WHERE request_id={stale.Request}");
        await f.Sql($"CREATE FUNCTION maintenance_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_UPGRADED'' AND NEW.entity_id={fail.Request} THEN RAISE EXCEPTION ''synthetic maintenance failure''; END IF; RETURN NEW; END'; CREATE TRIGGER maintenance_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION maintenance_failure()");
        try
        {
            var result=await service.ApplyAsync(plan,f.Admin,"Mixed batch fixture");
            Assert.Contains(result.Families,r=>r.RequestId==fail.Request&&r.Outcome=="Failed");Assert.Contains(result.Families,r=>r.RequestId==stale.Request&&r.Outcome=="Conflict");
            Assert.Contains(result.Families,r=>r.RequestId==valid.Request&&r.Outcome=="Applied");
            Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,fail.Request)).RootStatus);Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,stale.Request)).RootStatus);
            Assert.Equal("COMPLETED",(await Progress(f,valid.Request)).RootStatus);
            Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==fail.Request&&(a.Action=="REQUEST_FULFILLMENT_STATUS"||a.Action=="REQUEST_FULFILLMENT_UPGRADED")));
        }
        finally{await f.Sql("DROP TRIGGER maintenance_failure ON audit_logs;DROP FUNCTION maintenance_failure()");}
        var fresh=await MaintenancePlan(f);var repaired=await service.ApplyAsync(fresh,f.Admin,"Retry only after fresh preview");
        Assert.Equal(2,repaired.Families.Count(r=>r.Outcome=="Applied"));Assert.Null(f.Db.Database.CurrentTransaction);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenancePreservesCompletedTripWithMissingOperationalHistory()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeOperations:true);
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,10);
        await f.Sql($"UPDATE trips SET status='COMPLETED',completed_at=work_completed_at WHERE trip_id={trip}");
        await MaintenanceUpgrade(f,"operational_close_and_redelivery");
        var plan=await MaintenancePlan(f);var entry=plan.Families.Single(r=>r.RequestId==root);Assert.Equal("C",entry.Group);Assert.Contains("OperationalHistoryNeedsReview",entry.Reasons);
        var before=await MaintenanceStored(f);var audits=await f.Db.AuditLogs.CountAsync();
        await new RequestFulfillmentMaintenanceService(f.Db,f.Clock).ApplyAsync(plan,f.Admin,"Missing actor fixture");
        Assert.Equal(before,await MaintenanceStored(f));Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());Assert.False((await Progress(f,root)).CanAssessFinalCollection);
    }

    [Log31Fact]
    public async Task FulfillmentMaintenanceCommandPreviewAndApplyUseExplicitAdminAndExpectedDatabase()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);var target=await MaintenanceHistory(f,"full");await MaintenanceUpgrade(f);
        var directory=Path.Combine(Path.GetTempPath(),"log33-maintenance-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var plan=Path.Combine(directory,"preview.json");var report=Path.Combine(directory,"apply.json");
        IConfiguration Config(string mode,string expected="test_log31_execution")=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:DefaultConnection"]=Connection,["Migrations:ExpectedDatabase"]=expected,["fulfillment-maintenance"]=mode,
            ["maintenance-admin-id"]=f.Admin.ToString(),["maintenance-plan"]=plan,["maintenance-report"]=report,["maintenance-reason"]="Fixture CLI upgrade"
        }).Build();
        var outputText=new StringWriter();var errors=new StringWriter();var before=await MaintenanceStored(f);
        Assert.Equal(2,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("preview","wrong_database"),outputText,errors));Assert.False(File.Exists(plan));
        Assert.Equal(0,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("preview"),outputText,errors));Assert.Equal(before,await MaintenanceStored(f));
        var preview=JsonSerializer.Deserialize<FulfillmentMaintenancePlan>(await File.ReadAllTextAsync(plan),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Contains(preview.Families,r=>r.RequestId==target.Request&&r.Group=="B");
        Assert.Equal(0,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("apply"),outputText,errors));Assert.True(File.Exists(report));Assert.Equal("COMPLETED",(await Progress(f,target.Request)).RootStatus);
        Assert.Equal(2,await FulfillmentMaintenanceCommands.ExecuteAsync(Config("apply"),outputText,errors)); // Existing report is never overwritten or re-applied blindly.
    }
}
