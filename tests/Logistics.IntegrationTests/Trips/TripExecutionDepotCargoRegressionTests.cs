using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task CollectedEightOfTenRequiresOnlyTheUndeliveredRemainderAndNoWarehouseApprovalToRelease()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        Assert.Equal("log31_test",await new NpgsqlCommand("SELECT current_user",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=90}.ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        foreach(var delivered in new[]{6,8})
        {
            await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
            foreach(var migration in new MigrationCatalog().Scripts)
            {await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(migration.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
            var seed=await TripExecutionSeed.CreateAsync(c);
            await Sql($"UPDATE cargo_lots SET quantity=10,weight_kg=10 WHERE request_id={seed.Request}");
            var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Cargo fixture',2500,100) RETURNING vehicle_type_id");
            var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Cargo driver','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
            var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
            await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
            var start=DateTimeOffset.Parse("2030-01-07T08:00:00+07:00").ToUniversalTime();
            var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-t',{seed.Request},'{start:O}') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
            await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
            var planning=new TripPlanningService(db,new Routes(),TimeProvider.System,TestDepot);
            var plan=await planning.PreviewTripAsync(trip,default);var t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
            await planning.ApplyAsync(trip,new(t.RowVersion,plan.Basis,start),seed.Admin,default);db.ChangeTracker.Clear();
            t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
            await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(trip,driver,seed.Admin,t.RowVersion,t.PlanningBasis!,default);db.ChangeTracker.Clear();
            var service=new TripExecutionService(db,TimeProvider.System,TestDepot,
                new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),new Routes());
            var p=await service.ReadAsync(seed.DriverAccount,trip,default);
            p=await Cmd("start");
            var pickup=p.Stops.Single(s=>s.Kind=="Pickup").Id;var delivery=p.Stops.Single(s=>s.Kind=="Delivery").Id;var lot=p.Stops[0].Cargo[0].Id;
            foreach(var stop in new[]{pickup,delivery})
            {
                p=await Cmd("arrive",stop);p=await Cmd("service",stop);
                await Evidence("TRIP_STOP",stop);
                var quantity=stop==pickup?8:delivered;
                p=await service.CommandAsync(seed.DriverAccount,trip,"result",stop,
                    new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,quantity,quantity,"fixture partial receipt/delivery")]),default);
            }
            Assert.NotNull(p.CustomerCompletedAt);
            if(delivered==6)
            {
                Assert.Null(p.WorkCompletedAt);
                await Assert.ThrowsAsync<ConflictException>(()=>Cmd("finish"));db.ChangeTracker.Clear();
                p=await Cmd("company-arrive");Assert.Null(p.WorkCompletedAt);Assert.False(p.DepotReturn!.CanStart);
                await Evidence("RETURN_HANDOVER",p.Handover!.Id);
                p=await service.CommandAsync(seed.DriverAccount,trip,"handover",null,
                    new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,2,0,"two held bags","Intact")]),default);
                Assert.Equal(2,p.Handover!.Items.Single().Quantity);Assert.Null(p.Handover.ConfirmedAt);
                var completed=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
                Assert.StartsWith("Company:",completed.WorkEndSource);Assert.Equal(10.9m,completed.WorkEndLatitude);
                Assert.Equal(true,await new NpgsqlCommand($"SELECT public.has_actual_completion({trip},{driver})",c).ExecuteScalarAsync());
            }
            else
            {
                Assert.Equal(p.Stops.Single(s=>s.Id==delivery).CompletedAt,p.WorkCompletedAt);
                Assert.Null(p.Handover);Assert.True(p.DepotReturn!.CanStart);
                Assert.Equal("TripStop:"+delivery,(await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).WorkEndSource);
            }
            Assert.NotNull(p.WorkCompletedAt);Assert.False(p.CanWrite);
            Assert.Null((await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).CurrentDriverId);
            Assert.False((await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==trip)).IsCurrent);
            output.WriteLine($"Plan10 / collected8 / delivered{delivered}: held {8-delivered}; driver released without warehouse approval; uncollected2 excluded.");
            async Task<ExecutionProgress> Cmd(string action,long? stop=null)=>await service.CommandAsync(seed.DriverAccount,trip,action,stop,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
            // Database metadata fixture only. Real PNG validation/storage/upload is covered by the existing execution suite.
            async Task Evidence(string kind,long id)=>await Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('{kind}',{id},'fixture.png','image/png',1,repeat('a',64),'{seed.Code}-{kind}-{id}-metadata-fixture.bin',{seed.DriverAccount})");
        }
    }
}
