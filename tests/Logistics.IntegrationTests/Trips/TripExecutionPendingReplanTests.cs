using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Net;
using System.Net.Http.Json;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task TripPlanningWritesPreserveTheSameInstantAndVietnamWorkShiftForLocalAndUtcInputs()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync(futurePlans: true);
        var seed = await TripExecutionSeed.CreateAsync(fixture.Connection);
        var vietnamOffset = TimeSpan.FromHours(7);
        var localStart = fixture.Day.ToOffset(vietnamOffset).AddMinutes(30);
        Assert.Equal(new TimeOnly(6, 30), TimeOnly.FromDateTime(localStart.DateTime));
        Assert.Equal(localStart.Date.AddDays(-1), localStart.UtcDateTime.Date);

        using var factory = new TripExecutionApiFactory(planningRoutes: true);
        using var admin = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(fixture.Admin));
        using var created = await admin.PostAsJsonAsync("/api/trips", new CreateTripRequest(seed.Request, localStart,
            localStart.AddHours(1), ConfirmedCustomerContact: true, CustomerContactNote: "Synthetic time-offset regression"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var trip = Assert.IsType<TripDetailResponse>(await created.Content.ReadFromJsonAsync<TripDetailResponse>()).Trip;
        var path = $"/api/trips/{trip.Id}";
        using var previewResponse = await admin.PostAsync($"{path}/planning-preview", null);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = Assert.IsType<PlanningResult>(await previewResponse.Content.ReadFromJsonAsync<PlanningResult>());

        var version = trip.RowVersion;
        foreach (var startAt in Formats(localStart))
        {
            using var saved = await admin.PutAsJsonAsync($"{path}/planning", new { rowVersion = version, preview.Basis, startAt });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            version = await AssertSaved(localStart, assigned: false);
        }
        var candidates = await admin.GetFromJsonAsync<DriverPlanningResult[]>($"{path}/assignment-candidates");
        var driver = Assert.Single(candidates!, candidate => candidate.DriverId == fixture.Driver);
        Assert.Equal("Eligible", driver.Outcome);
        using var assigned = await admin.PostAsJsonAsync($"{path}/assignments", new
        {
            driverId = fixture.Driver, rowVersion = version, planningBasis = preview.Basis, driver.ChainBasis
        });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);

        var replannedStart = localStart.AddMinutes(5);
        foreach (var startAt in Formats(replannedStart))
        {
            using var newPreviewResponse = await admin.PostAsJsonAsync($"{path}/assigned-plan-preview", new { startAt });
            Assert.Equal(HttpStatusCode.OK, newPreviewResponse.StatusCode);
            var replan = Assert.IsType<AssignedReplanPreview>(await newPreviewResponse.Content.ReadFromJsonAsync<AssignedReplanPreview>());
            Assert.Equal("Eligible", replan.Driver.Outcome);
            Assert.NotNull(driver.CoveringShiftId);
            Assert.Equal(driver.CoveringShiftId, replan.Driver.CoveringShiftId);
            Assert.Equal(localStart.Date, replan.Driver.CoveringShiftStartAt!.Value.ToOffset(vietnamOffset).Date);
            Assert.Equal(replannedStart.ToUniversalTime(), replan.Plan.StartAt);

            using var saved = await admin.PutAsJsonAsync($"{path}/assigned-plan", new
            {
                replan.RowVersion, replan.AssignmentId, replan.Plan.Basis, startAt, commandId = Guid.NewGuid(), replan.PreviewBasis
            });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            await AssertSaved(replannedStart, assigned: true);
        }

        static string[] Formats(DateTimeOffset instant) => [instant.ToString("O"), instant.UtcDateTime.ToString("O")];

        async Task<long> AssertSaved(DateTimeOffset expectedLocal, bool assigned)
        {
            var expectedUtc = expectedLocal.ToUniversalTime();
            var stored = Assert.IsType<TripPlanningReadResponse>(await admin.GetFromJsonAsync<TripPlanningReadResponse>($"{path}/planning"));
            Assert.True(stored.IsCurrent);
            var plan = Assert.IsType<PlanningResult>(stored.Plan);
            var row = await fixture.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip.Id);
            Assert.Equal(expectedUtc, row.ExecutionStartAt);
            Assert.Equal(expectedLocal.DateTime, row.ExecutionStartAt!.Value.ToOffset(vietnamOffset).DateTime);
            Assert.Equal(TimeSpan.Zero, plan.StartAt!.Value.Offset);
            Assert.Equal(expectedUtc, plan.StartAt);
            Assert.Equal(expectedUtc.AddMinutes(50), row.ExecutionCompletionAt);
            Assert.Equal(expectedUtc.AddMinutes(80), row.OccupiedUntil);
            Assert.Equal(row.ExecutionCompletionAt, plan.CompletionAt);
            Assert.Equal(row.OccupiedUntil, plan.OccupiedUntil);
            if (assigned)
            {
                Assert.Equal(expectedUtc, row.PlannedStartAt);
                Assert.Equal(row.ExecutionCompletionAt, row.PlannedEndAt);
            }
            return stored.RowVersion;
        }
    }

    [Log31Fact]
    public async Task UntouchedPendingRowsSurviveAssignedReplanUpgradeAndActualWorkStillBlocksServiceAndSql()
    {
        const string correction="20261126_090000_LOG_31_allow_untouched_pending_replan.sql";
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        Assert.Equal("log31_test",await new NpgsqlCommand("SELECT current_user",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=90}.ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts=new MigrationCatalog().Scripts;
        foreach(var script in scripts.Where(s=>!s.Name.EndsWith(correction)))await Apply(script.Sql);
        var seed=await TripExecutionSeed.CreateAsync(c);
        var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Pending fixture',1000,100) RETURNING vehicle_type_id");
        var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Pending fixture','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
        var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        var start=DateTimeOffset.Parse("2030-01-07T08:00:00+07:00").ToUniversalTime();
        var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{seed.Code}-t',{seed.Request},'{start:O}','{start.AddHours(1):O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
        var planning=new TripPlanningService(db,new Routes(),TimeProvider.System,TestDepot);
        var plan=await planning.PreviewTripAsync(trip,default);var t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        await planning.ApplyAsync(trip,new(t.RowVersion,plan.Basis,start),seed.Admin,default);db.ChangeTracker.Clear();
        t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(trip,driver,seed.Admin,t.RowVersion,t.PlanningBasis!,default);db.ChangeTracker.Clear();

        // No result rows: the established path continues to work before/after correction.
        Assert.Empty(await Rows());var emptyPreview=await Preview();Assert.Equal("Eligible",emptyPreview.Driver.Outcome);
        await planning.ReplanAssignedAsync(trip,Input(emptyPreview),seed.Admin,default);db.ChangeTracker.Clear();
        await Sql($"""
            INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,expected_weight_kg,result_status,note)
            SELECT s.trip_stop_id,l.cargo_lot_id,l.quantity,l.weight_kg,'PENDING','untouched planned row'
            FROM trip_stops s JOIN cargo_lots l ON l.request_id={seed.Request}
              AND CASE WHEN s.stop_type='PICKUP' THEN l.pickup_stop_id ELSE l.delivery_stop_id END=s.request_stop_id
            WHERE s.trip_id={trip}
            """);
        var pendingBefore=await Rows();Assert.Equal(2,pendingBefore.Length);
        Assert.All(pendingBefore,r=>{Assert.Equal(StopCargoResultStatus.Pending,r.ResultStatus);Assert.Null(r.ActualQuantity);Assert.Null(r.ActualWeightKg);});
        var beforeUpgrade=await Preview();Assert.Equal("Eligible",beforeUpgrade.Driver.Outcome);
        // Reproduce the old DB guard with valid data, then upgrade in-place without resetting rows.
        var oldGuard=await Assert.ThrowsAsync<PostgresException>(()=>ShiftSql());Assert.Equal("P3107",oldGuard.SqlState);
        await Apply(Assert.Single(scripts,s=>s.Name.EndsWith(correction)).Sql);
        await ShiftSql();db.ChangeTracker.Clear();
        Assert.Equal(pendingBefore,await Rows());

        using var factory=new TripExecutionApiFactory(planningRoutes:true);
        using var admin=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        admin.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(seed.Admin));
        using var previewResponse=await admin.PostAsJsonAsync($"/api/trips/{trip}/assigned-plan-preview",new PlanningInput(start.AddMinutes(20)));
        Assert.Equal(HttpStatusCode.OK,previewResponse.StatusCode);
        var pendingPreview=(await previewResponse.Content.ReadFromJsonAsync<AssignedReplanPreview>())!;
        Assert.Equal("Eligible",pendingPreview.Driver.Outcome);
        var input=Input(pendingPreview);
        var auditBefore=await db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_ASSIGNED_REPLANNED");
        using(var saved=await admin.PutAsJsonAsync($"/api/trips/{trip}/assigned-plan",input))Assert.Equal(HttpStatusCode.OK,saved.StatusCode);
        using(var replay=await admin.PutAsJsonAsync($"/api/trips/{trip}/assigned-plan",input))Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
        db.ChangeTracker.Clear();Assert.Equal(pendingBefore,await Rows());
        Assert.Equal(auditBefore+1,await db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_ASSIGNED_REPLANNED"));
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ReplanAssignedAsync(trip,input with {CommandId=Guid.NewGuid()},seed.Admin,default));
        using var driverHttp=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        driverHttp.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(seed.DriverAccount));
        var driverView=await driverHttp.GetFromJsonAsync<ExecutionProgress>($"/api/trip-execution/{trip}");
        Assert.Equal(pendingPreview.Plan.StartAt,driverView!.PlannedStartAt);Assert.Equal(pendingPreview.Plan.CompletionAt,driverView.PlannedCompletionAt);
        Assert.Equal(driver,(await db.TripAssignments.SingleAsync(a=>a.Id==pendingPreview.AssignmentId)).DriverId);

        var pickup=await db.TripStops.AsNoTracking().SingleAsync(s=>s.TripId==trip&&s.StopType==StopType.Pickup);
        var pickupRow=pendingBefore.Single(r=>r.TripStopId==pickup.Id);
        // The schema itself rejects contradictory PENDING values; NULL never means zero.
        foreach(var values in new[]{"actual_quantity=0","actual_weight_kg=0","actual_quantity=0,actual_weight_kg=0"})
        {
            var error=await Assert.ThrowsAsync<PostgresException>(()=>Sql($"UPDATE stop_cargo_results SET {values} WHERE stop_cargo_result_id={pickupRow.Id}"));
            Assert.Contains("PENDING",error.MessageText);Assert.Equal("P0001",error.SqlState);
        }
        Assert.Equal(pendingBefore,await Rows());
        foreach(var (status,amount) in new[]{("MISSING",0),("PARTIAL",50),("FULL",100)})
            await Reject($"UPDATE stop_cargo_results SET result_status='{status}',actual_quantity={amount},actual_weight_kg={amount},note='actual result' WHERE stop_cargo_result_id={pickupRow.Id}");
        // Isolate each actual-work signal using a rolled-back transaction, leaving the same Pending rows intact.
        foreach(var changed in new[]{
            $"UPDATE trip_assignments SET started_at=CURRENT_TIMESTAMP WHERE trip_id={trip} AND is_current",
            $"UPDATE trips SET actual_start_at=CURRENT_TIMESTAMP,status='IN_PROGRESS' WHERE trip_id={trip}",
            $"UPDATE trip_stops SET arrived_at=CURRENT_TIMESTAMP,status='ARRIVED' WHERE trip_stop_id={pickup.Id}",
            $"UPDATE trip_stops SET arrived_at=CURRENT_TIMESTAMP,service_started_at=CURRENT_TIMESTAMP,status='IN_SERVICE' WHERE trip_stop_id={pickup.Id}",
            $"INSERT INTO return_handovers(trip_id,driver_id,status) VALUES ({trip},{driver},'PENDING')"})await Reject(changed);
        Assert.Equal(pendingBefore,await Rows());

        // Pending rows also remain safe under simultaneous start/replan using the same version.
        var racePreview=await Preview();
        async Task<Exception?> Race(bool depart)
        {
            await using var separate=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            try {
                if(depart)await Execution(separate).CommandAsync(seed.DriverAccount,trip,"start",null,new ExecutionCommand(racePreview.RowVersion,Guid.NewGuid()),default);
                else await new TripPlanningService(separate,new Routes(),TimeProvider.System,TestDepot).ReplanAssignedAsync(trip,Input(racePreview),seed.Admin,default);
                return null;
            }catch(Exception e){return e;}
        }
        var race=await Task.WhenAll(Race(true),Race(false));Assert.Single(race,e=>e==null);Assert.Single(race,e=>e is ConflictException);
        db.ChangeTracker.Clear();var afterRace=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        if(afterRace.ActualStartAt==null)await Execution(db).CommandAsync(seed.DriverAccount,trip,"start",null,new ExecutionCommand(afterRace.RowVersion,Guid.NewGuid()),default);
        await Assert.ThrowsAsync<ConflictException>(()=>Preview());
        // Reuse the exact pending row for a genuine recorded zero; no delete/reinsert workaround.
        var execution=Execution(db);var progress=await execution.ReadAsync(seed.DriverAccount,trip,default);
        foreach(var action in new[]{"arrive","service"})progress=await execution.CommandAsync(seed.DriverAccount,trip,action,pickup.Id,new ExecutionCommand(progress.RowVersion,Guid.NewGuid()),default);
        progress=await execution.CommandAsync(seed.DriverAccount,trip,"result",pickup.Id,new StopResultInput(progress.RowVersion,Guid.NewGuid(),[new(pickupRow.CargoLotId,0,0,"source empty")]),default);
        db.ChangeTracker.Clear();var actual=await db.StopCargoResults.AsNoTracking().SingleAsync(r=>r.Id==pickupRow.Id);
        Assert.Equal(0,actual.ActualQuantity);Assert.Equal(0,actual.ActualWeightKg);Assert.Equal(StopCargoResultStatus.Missing,actual.ResultStatus);
        await Assert.ThrowsAsync<ConflictException>(()=>Preview());
        Assert.Equal("P3107",(await Assert.ThrowsAsync<PostgresException>(()=>ShiftSql())).SqlState);
        var delivery=progress.Stops.Single(s=>s.Kind=="Delivery");
        progress=await execution.CommandAsync(seed.DriverAccount,trip,"result",delivery.Id,new StopResultInput(progress.RowVersion,Guid.NewGuid(),[new(pickupRow.CargoLotId,0,0,null)],true),default);
        Assert.Null(progress.Stops.Single(s=>s.Id==delivery.Id).ArrivedAt);
        progress=await execution.CommandAsync(seed.DriverAccount,trip,"finish",null,new ExecutionCommand(progress.RowVersion,Guid.NewGuid()),default);
        Assert.NotNull(progress.WorkCompletedAt);Assert.Null(progress.Handover);
        await Assert.ThrowsAsync<ConflictException>(()=>Preview());Assert.Equal(pendingBefore.Select(r=>r.Id).Order(),(await Rows()).Select(r=>r.Id).Order());

        async Task Apply(string sql){await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
        Task<AssignedReplanPreview> Preview()=>planning.PreviewAssignedAsync(trip,start.AddMinutes(30),seed.Admin,default);
        AssignedReplanInput Input(AssignedReplanPreview p)=>new(p.RowVersion,p.AssignmentId,p.Plan.Basis,p.Plan.StartAt!.Value,Guid.NewGuid(),p.PreviewBasis);
        Task ShiftSql()=>Sql($"UPDATE trips SET planned_start_at=planned_start_at+interval '1 minute',planned_end_at=planned_end_at+interval '1 minute',execution_start_at=execution_start_at+interval '1 minute',execution_completion_at=execution_completion_at+interval '1 minute',occupied_until=occupied_until+interval '1 minute' WHERE trip_id={trip}");
        Task<PendingRow[]> Rows()=>db.StopCargoResults.AsNoTracking().Where(r=>r.TripStop.TripId==trip).OrderBy(r=>r.Id)
            .Select(r=>new PendingRow(r.Id,r.TripStopId,r.CargoLotId,r.ExpectedQuantity,r.ExpectedWeightKg,r.ActualQuantity,r.ActualWeightKg,r.ResultStatus,r.Note)).ToArrayAsync();
        async Task Reject(string mutation)
        {
            await using var tx=await c.BeginTransactionAsync();await db.Database.UseTransactionAsync(tx);
            try {
                await new NpgsqlCommand(mutation,c,tx).ExecuteNonQueryAsync();
                await Assert.ThrowsAsync<ConflictException>(()=>Preview());
                Assert.Equal("P3107",(await Assert.ThrowsAsync<PostgresException>(()=>ShiftSql())).SqlState);
            } finally {await tx.RollbackAsync();await db.Database.UseTransactionAsync(null);db.ChangeTracker.Clear();}
        }
        TripExecutionService Execution(LogisticsDbContext context)=>new(context,TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions()),
            new ExecutionFileStore(Microsoft.Extensions.Options.Options.Create(new ExecutionStorageOptions()),new Logistics.Infrastructure.Contracts.ContractEvidenceInspector()));
    }
    private sealed record PendingRow(long Id,long TripStopId,long CargoLotId,decimal ExpectedQuantity,decimal ExpectedWeightKg,
        decimal? ActualQuantity,decimal? ActualWeightKg,StopCargoResultStatus ResultStatus,string? Note);
}
