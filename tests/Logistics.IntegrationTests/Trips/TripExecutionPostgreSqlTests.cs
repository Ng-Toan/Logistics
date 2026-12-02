using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Realtime;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Npgsql;
using System.Net.Http.Json;
using System.Net;

namespace Logistics.IntegrationTests.Trips;

public sealed class Log31FactAttribute : FactAttribute
{
    public Log31FactAttribute() { if(Environment.GetEnvironmentVariable("LOGISTICS_LOG31_DISPOSABLE")!="1") Skip="Requires the dedicated LOG-31 disposable PostgreSQL container at port 55431."; }
}

[Collection(Logistics.IntegrationTests.Support.Log31PostgreSqlCollection.Name)]
[Trait("Category", "Log31PostgreSql")]
public sealed partial class TripExecutionPostgreSqlTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Connection=Logistics.IntegrationTests.Support.Log31PostgreSql.ConnectionString;
    // Synthetic location only; never deploy these coordinates as company data.
    private static IOptions<CompanyHandoverOptions> TestDepot => Options.Create(new CompanyHandoverOptions
        { Latitude=10.9m,Longitude=106.7m,VerificationSource="synthetic depot fixture only" });
    [Log31Fact]
    public async Task FreshCatalogBootstrapsAllExecutionColumnsWithoutFabricatingData()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        await new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public",c).ExecuteNonQueryAsync();
        foreach(var script in new MigrationCatalog().Scripts)
        {await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(script.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
        Assert.Equal(0L,await new NpgsqlCommand("SELECT count(*) FROM trips",c).ExecuteScalarAsync());
        Assert.Equal(1L,await new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name='trips' AND column_name='work_completed_at'",c).ExecuteScalarAsync());
    }
    [Log31Fact]
    public async Task FreshAndUpgrade_QuantityEvidenceHandoverIdempotencyGpsAndCompletionStayConsistent()
    {
        await using var connection=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",connection).ExecuteScalarAsync());
        // This exact database is disposable, provisioned only by the LOG-31 isolated runner.
        await new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public",connection).ExecuteNonQueryAsync();
        var catalog=new MigrationCatalog();
        foreach(var script in catalog.Scripts.TakeWhile(s=>!s.Name.Contains("LOG_31"))) await Apply(script);
        var seeded=await TripExecutionSeed.CreateAsync(connection);
        await new NpgsqlCommand($"UPDATE request_stops SET sequence_number=3 WHERE request_id={seeded.Request} AND stop_type='DELIVERY'",connection).ExecuteNonQueryAsync();
        var extraPickup=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES ({seeded.Request},'PICKUP',2,'Other source','0901234567','Other source address',10.01,106.01,CURRENT_TIMESTAMP) RETURNING request_stop_id",connection).ExecuteScalarAsync());
        var extraDelivery=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES ({seeded.Request},'DELIVERY',4,'Other recipient','0901234567','Other recipient address',10.02,106.02,CURRENT_TIMESTAMP) RETURNING request_stop_id",connection).ExecuteScalarAsync());
        var originalDelivery=Convert.ToInt64(await new NpgsqlCommand($"SELECT request_stop_id FROM request_stops WHERE request_id={seeded.Request} AND sequence_number=3",connection).ExecuteScalarAsync());
        var mixedLot=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES ({seeded.Request},{extraPickup},{originalDelivery},'MIXED','Uncollected mixed line',10,'BOX',10,1) RETURNING cargo_lot_id",connection).ExecuteScalarAsync());
        var emptyLot=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES ({seeded.Request},{extraPickup},{extraDelivery},'EMPTY','Uncollected skipped stop',5,'BOX',5,1) RETURNING cargo_lot_id",connection).ExecuteScalarAsync());
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
        var planned=DateTimeOffset.Parse("2030-01-07T07:00:00+07:00").ToUniversalTime();
        var tripId=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('L31-TRIP',{seeded.Request},'{planned:O}','{planned.AddHours(3):O}') RETURNING trip_id",connection).ExecuteScalarAsync());
        await new NpgsqlCommand($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {tripId},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seeded.Request}",connection).ExecuteNonQueryAsync();
        foreach(var script in catalog.Scripts.SkipWhile(s=>!s.Name.Contains("LOG_31"))) await Apply(script);
        var legacy=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId);
        Assert.Null(legacy.WorkCompletedAt);Assert.Equal(planned,legacy.PlannedStartAt);
        var vehicle=Convert.ToInt64(await new NpgsqlCommand("INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('L31-V','Test',1000,100) RETURNING vehicle_type_id",connection).ExecuteScalarAsync());
        var driver=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seeded.DriverAccount},{vehicle},'L31-DRV','Fixture Driver','0901234567','L31-LICENSE','2031-01-01') RETURNING driver_id",connection).ExecuteScalarAsync());
        var schedule=Convert.ToInt64(await new NpgsqlCommand("INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('L31-SCH','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id",connection).ExecuteScalarAsync());
        await new NpgsqlCommand($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')",connection).ExecuteNonQueryAsync();
        var planning=new TripPlanningService(db,new Routes(),TimeProvider.System,TestDepot);
        var preview=await planning.PreviewTripAsync(tripId,default);Assert.Equal("Calculated",preview.Outcome);
        await planning.ApplyAsync(tripId,new(legacy.RowVersion,preview.Basis,planned),seeded.Admin,default);
        db.ChangeTracker.Clear();var saved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(tripId,driver,seeded.Admin,saved.RowVersion,saved.PlanningBasis!,default);
        db.ChangeTracker.Clear();
        var storage=Path.Combine(Path.GetTempPath(),"log31-evidence-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(storage);
        var service=new TripExecutionService(db,TimeProvider.System,Options.Create(new CompanyHandoverOptions
            {Latitude=10.9m,Longitude=106.7m,VerificationSource="synthetic test only"}),
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions{RootPath=storage}),new ContractEvidenceInspector()));
        var p=await service.ReadAsync(seeded.DriverAccount,tripId,default);
        Assert.True(p.CanStart);Assert.Null(p.DepartedAt);
        var start=new ExecutionCommand(p.RowVersion,Guid.NewGuid());
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"start",null,start,default);
        var replay=await service.CommandAsync(seeded.DriverAccount,tripId,"start",null,start,default);Assert.Equal(p.DepartedAt,replay.DepartedAt);
        async Task<ExecutionProgress> ReplayConcurrent()
        {
            await using var independent=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            return await NewService(independent).CommandAsync(seeded.DriverAccount,tripId,"start",null,start,default);
        }
        Assert.All(await Task.WhenAll(ReplayConcurrent(),ReplayConcurrent()),x=>Assert.Equal(p.DepartedAt,x.DepartedAt));
        Assert.Single(await db.AuditLogs.Where(a=>a.Action=="EXECUTION_START").ToListAsync());
        var pickup=p.Stops.First(s=>s.Kind=="Pickup");var delivery=p.Stops.First(s=>s.Kind=="Delivery");var lot=pickup.Cargo.Single().Id;
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seeded.DriverAccount,tripId,"arrive",delivery.Id,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));db.ChangeTracker.Clear();
        var otherAccount=Convert.ToInt64(await new NpgsqlCommand("INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('L31-other',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id",connection).ExecuteScalarAsync());
        await Assert.ThrowsAsync<NotFoundException>(()=>service.ReadAsync(otherAccount,tripId,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CommandAsync(seeded.DriverAccount,tripId,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),[]),default));
        p=await Cmd("arrive",pickup.Id);p=await Cmd("service",pickup.Id);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(seeded.DriverAccount,tripId,"result",pickup.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,70,70,"received partially")]),default));db.ChangeTracker.Clear();
        // Tiny valid PNG, preserved byte-for-byte by the real decoder/store.
        using var bitmap=new SkiaSharp.SKBitmap(2,2);using var image=SkiaSharp.SKImage.FromBitmap(bitmap);using var data=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);var png=data.ToArray();
        var file=await service.UploadAsync(seeded.DriverAccount,tripId,pickup.Id,"pickup.png","image/png",png,default);
        Assert.Equal(png,(await service.DownloadAsync(seeded.DriverAccount,tripId,file.Id,default)).Bytes);
        Assert.Equal(file.Id,(await service.UploadAsync(seeded.DriverAccount,tripId,pickup.Id,"pickup.png","image/png",png,default)).Id);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(seeded.DriverAccount,tripId,pickup.Id,"bad.png","image/png",[1,2,3],default));
        for(var i=1;i<=9;i++)await service.UploadAsync(seeded.DriverAccount,tripId,pickup.Id,$"image-{i}.png","image/png",SmallImage(i),default);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(seeded.DriverAccount,tripId,pickup.Id,"eleventh.png","image/png",SmallImage(11),default));
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"result",pickup.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,70,70,"30 not collected")]),default);
        Assert.Equal(70,p.Stops.Single(s=>s.Id==pickup.Id).Cargo.Single().ActualQuantity);
        await Assert.ThrowsAsync<PostgresException>(()=>new NpgsqlCommand($"UPDATE stop_cargo_results SET actual_quantity=1 WHERE cargo_lot_id={lot}",connection).ExecuteNonQueryAsync());
        var anotherPickup=p.Stops.Single(s=>s.Kind=="Pickup"&&s.Id!=pickup.Id);
        p=await Cmd("arrive",anotherPickup.Id);p=await Cmd("service",anotherPickup.Id);
        var big1=LargeImage(1);var big2=LargeImage(2);var big3=LargeImage(3);
        Assert.InRange(big1.Length,3_333_334,5_000_000);
        await service.UploadAsync(seeded.DriverAccount,tripId,anotherPickup.Id,"large-1.png","image/png",big1,default);
        await service.UploadAsync(seeded.DriverAccount,tripId,anotherPickup.Id,"large-2.png","image/png",big2,default);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(seeded.DriverAccount,tripId,anotherPickup.Id,"large-3.png","image/png",big3,default));
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"result",anotherPickup.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(mixedLot,0,0,"source empty"),new(emptyLot,0,0,"source empty")]),default);
        p=await Cmd("arrive",delivery.Id);p=await Cmd("service",delivery.Id);
        await service.UploadAsync(seeded.DriverAccount,tripId,delivery.Id,"delivery.png","image/png",png,default);
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"result",delivery.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,50,50,"20 not delivered"),new(mixedLot,0,0,null)]),default);
        var emptyStop=p.Stops.Single(s=>s.Kind=="Delivery"&&s.Id!=delivery.Id);
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"result",emptyStop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(emptyLot,0,0,null)],true),default);
        Assert.Null(p.Stops.Single(s=>s.Id==emptyStop.Id).ArrivedAt);
        var cargo=p.Stops.Single(s=>s.Id==delivery.Id).Cargo.Single(c=>c.Id==lot);Assert.Equal(30,cargo.ExpectedQuantity-cargo.CollectedQuantity);Assert.Equal(20,cargo.CollectedQuantity-cargo.DeliveredQuantity);
        Assert.Null(p.WorkCompletedAt);Assert.NotNull(p.CustomerCompletedAt);
        await Assert.ThrowsAsync<ConflictException>(()=>Cmd("finish",null));db.ChangeTracker.Clear();
        var gps=new RealtimeTripService(db,TimeProvider.System);
        await new NpgsqlCommand($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({otherAccount},{vehicle},'L31-OTHER-DRV','Unassigned fixture','0912345678','L31-OTHER-LICENSE','2031-01-01')",connection).ExecuteNonQueryAsync();
        var denied=await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(otherAccount,new(tripId,10,106,10,false,DateTimeOffset.UtcNow,Guid.NewGuid()),default));
        Assert.Equal("Driver không được gửi vị trí cho chuyến này.",denied.Message);
        Assert.False(await db.GpsLocations.AnyAsync());Assert.False(await db.GpsRealtimeOutbox.AnyAsync());
        await Assert.ThrowsAsync<BadRequestException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,false),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,false,DateTimeOffset.UtcNow.AddMinutes(1),Guid.NewGuid()),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,true,DateTimeOffset.UtcNow,Guid.NewGuid()),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,false,DateTimeOffset.UtcNow.AddMinutes(-2),Guid.NewGuid()),default));
        await new NpgsqlCommand($"UPDATE accounts SET status='LOCKED' WHERE account_id={seeded.DriverAccount}",connection).ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,false,DateTimeOffset.UtcNow,Guid.NewGuid()),default));db.ChangeTracker.Clear();
        await new NpgsqlCommand($"UPDATE accounts SET status='ACTIVE' WHERE account_id={seeded.DriverAccount}",connection).ExecuteNonQueryAsync();
        var sample=new DriverLocationRequest(tripId,10,106,10,false,DateTimeOffset.UtcNow,Guid.NewGuid());
        var gpsClock=new MutableClock(sample.CapturedAt!.Value.AddTicks(-sample.CapturedAt.Value.Ticks%TimeSpan.TicksPerMillisecond).AddMilliseconds(1));gps=new RealtimeTripService(db,gpsClock);
        await gps.RecordLocationAsync(seeded.DriverAccount,sample,default);
        await Assert.ThrowsAsync<ConflictException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,sample,default));db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<ConflictException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,sample with {SampleId=Guid.NewGuid()},default));db.ChangeTracker.Clear();
        gpsClock.Now=gpsClock.Now.AddMilliseconds(29999);
        await Assert.ThrowsAsync<ConflictException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,sample with {SampleId=Guid.NewGuid(),CapturedAt=gpsClock.Now},default));db.ChangeTracker.Clear();
        gpsClock.Now=gpsClock.Now.AddMilliseconds(1);
        await Assert.ThrowsAsync<ConflictException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,sample with {SampleId=Guid.NewGuid()},default));db.ChangeTracker.Clear();
        await gps.RecordLocationAsync(seeded.DriverAccount,sample with {SampleId=Guid.NewGuid(),CapturedAt=gpsClock.Now},default);
        p=await Cmd("company-arrive",null);
        await service.UploadAsync(seeded.DriverAccount,tripId,null,"handover.png","image/png",png,default);
        var handover=new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,20,0,"undelivered","Intact")]);
        p=await service.CommandAsync(seeded.DriverAccount,tripId,"handover",null,handover,default);
        Assert.NotNull(p.WorkCompletedAt);Assert.Equal("AwaitingReconciliation",p.Status);Assert.False(p.CanWrite);
        Assert.Equal("HandedOver",p.Handover!.Status);Assert.Null(p.Handover.ConfirmedAt);
        Assert.False(await db.TripAssignments.AnyAsync(a=>a.TripId==tripId && a.IsCurrent));
        await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(seeded.DriverAccount,new(tripId,10,106,10,false,DateTimeOffset.UtcNow,Guid.NewGuid()),default));db.ChangeTracker.Clear();
        var confirmation=new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,20,0,null)]);
        var cargoCountBeforeConfirmation=await db.CargoLots.CountAsync();
        p=await service.CommandAsync(seeded.Admin,tripId,"confirm-handover",null,confirmation,default);
        p=await service.CommandAsync(seeded.Admin,tripId,"confirm-handover",null,confirmation,default);
        Assert.Equal(1,await db.AuditLogs.CountAsync(a=>a.Action=="EXECUTION_CONFIRM_HANDOVER"));
        Assert.Equal("Confirmed",p.Handover!.Status);
        var received=Assert.Single(await db.ReturnHandoverItems.AsNoTracking().Where(i=>i.ReturnHandoverId==p.Handover.Id).ToListAsync());
        Assert.Equal(lot,received.CargoLotId);Assert.Equal(20,received.Quantity);
        Assert.Equal(cargoCountBeforeConfirmation,await db.CargoLots.CountAsync());
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seeded.Admin,tripId,"confirm-handover",null,
            new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,20,0,null)]),default));db.ChangeTracker.Clear();
        Assert.Equal(1,await db.ReturnHandoverItems.CountAsync(i=>i.ReturnHandoverId==p.Handover.Id));
        var t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId);
        Assert.Null(t.CompletedAt);Assert.True(t.WorkCompletedAt>=t.CustomerCompletedAt);
        var basis=ActualCompletionEvidence.Resolve(t,driver,await db.TripAssignments.AsNoTracking().Where(a=>a.TripId==tripId).ToListAsync(),
            await db.TripStops.AsNoTracking().Where(s=>s.TripId==tripId).ToListAsync(),await db.RequestStops.Where(s=>s.RequestId==seeded.Request).Select(s=>s.Id).ToListAsync(),DateTimeOffset.UtcNow);
        Assert.NotNull(basis);Assert.Equal(10.9m,basis.Endpoint.Latitude);
        Assert.Equal(true,await new NpgsqlCommand($"SELECT public.has_actual_completion({tripId},{driver})",connection).ExecuteScalarAsync());
        // Retention keeps unsent samples even after work ends, then honors both exact retention boundaries.
        var workEnd=t.WorkCompletedAt!.Value;
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,workEnd.AddDays(2),default));
        await new NpgsqlCommand("UPDATE gps_realtime_outbox SET published_at=CURRENT_TIMESTAMP",connection).ExecuteNonQueryAsync();
        var published=(DateTimeOffset)await db.GpsRealtimeOutbox.Select(o=>o.PublishedAt!.Value).Distinct().SingleAsync();
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1).AddMilliseconds(-1),default));
        Assert.Equal((2,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1),default));
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,workEnd.AddHours(24).AddMilliseconds(-1),default));
        Assert.Equal((0,2),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,workEnd.AddHours(24),default));
        Assert.Equal(14,await db.Attachments.CountAsync());Assert.NotNull((await db.ReturnHandovers.SingleAsync()).ConfirmedAt);
        // A second trip receives no cargo: delivery records 0 without an invented arrival or fresh image.
        db.ChangeTracker.Clear();var second=await TripExecutionSeed.CreateAsync(connection);
        var secondAt=planned.AddHours(3);
        var secondTrip=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('L31-ZERO',{second.Request},'{secondAt:O}','{secondAt.AddHours(3):O}') RETURNING trip_id",connection).ExecuteScalarAsync());
        await new NpgsqlCommand($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {secondTrip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={second.Request}",connection).ExecuteNonQueryAsync();
        var preview2=await planning.PreviewTripAsync(secondTrip,default);var pending2=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==secondTrip);
        await planning.ApplyAsync(secondTrip,new(pending2.RowVersion,preview2.Basis,secondAt),seeded.Admin,default);
        db.ChangeTracker.Clear();pending2=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==secondTrip);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(secondTrip,driver,seeded.Admin,pending2.RowVersion,pending2.PlanningBasis!,default);
        db.ChangeTracker.Clear();p=await service.ReadAsync(seeded.DriverAccount,secondTrip,default);
        p=await Do("start");var pick2=p.Stops.Single(s=>s.Kind=="Pickup");var drop2=p.Stops.Single(s=>s.Kind=="Delivery");var lot2=pick2.Cargo.Single().Id;
        p=await Do("arrive",pick2.Id);p=await Do("service",pick2.Id);
        p=await Do("result",pick2.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot2,0,0,"Source has no goods")]));
        p=await Do("result",drop2.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot2,0,0,null)],true));
        Assert.True(p.Stops.Single(s=>s.Id==drop2.Id).SkippedNoCargo);Assert.Null(p.Stops.Single(s=>s.Id==drop2.Id).ArrivedAt);
        p=await Do("finish");Assert.NotNull(p.WorkCompletedAt);Assert.Null(p.Handover);
        var completed2=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==secondTrip);Assert.Equal("TripStop:"+pick2.Id,completed2.WorkEndSource);
        Assert.Equal(true,await new NpgsqlCommand($"SELECT public.has_actual_completion({secondTrip},{driver})",connection).ExecuteScalarAsync());
        // Full receipt and delivery end at the actual customer visit, without a company handover.
        db.ChangeTracker.Clear();var fullSeed=await TripExecutionSeed.CreateAsync(connection);
        var fullAt=planned.AddHours(4);
        var fullTrip=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('L31-FULL',{fullSeed.Request},'{fullAt:O}','{fullAt.AddHours(2):O}') RETURNING trip_id",connection).ExecuteScalarAsync());
        await new NpgsqlCommand($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {fullTrip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={fullSeed.Request}",connection).ExecuteNonQueryAsync();
        var fullPreview=await planning.PreviewTripAsync(fullTrip,default);var fullSaved=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==fullTrip);
        await planning.ApplyAsync(fullTrip,new(fullSaved.RowVersion,fullPreview.Basis,fullAt),seeded.Admin,default);
        db.ChangeTracker.Clear();fullSaved=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==fullTrip);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(fullTrip,driver,seeded.Admin,fullSaved.RowVersion,fullSaved.PlanningBasis!,default);
        db.ChangeTracker.Clear();var full=await service.ReadAsync(seeded.DriverAccount,fullTrip,default);
        full=await service.CommandAsync(seeded.DriverAccount,fullTrip,"start",null,new ExecutionCommand(full.RowVersion,Guid.NewGuid()),default);
        Assert.Equal("Pickup",full.Stops.First().Kind);Assert.Equal("Delivery",full.Stops.Last().Kind);
        foreach(var stop in full.Stops)
        {
            full=await service.CommandAsync(seeded.DriverAccount,fullTrip,"arrive",stop.Id,new ExecutionCommand(full.RowVersion,Guid.NewGuid()),default);
            full=await service.CommandAsync(seeded.DriverAccount,fullTrip,"service",stop.Id,new ExecutionCommand(full.RowVersion,Guid.NewGuid()),default);
            await service.UploadAsync(seeded.DriverAccount,fullTrip,stop.Id,"full.png","image/png",png,default);
            full=await service.CommandAsync(seeded.DriverAccount,fullTrip,"result",stop.Id,new StopResultInput(full.RowVersion,Guid.NewGuid(),[new(stop.Cargo.Single().Id,100,100,null)]),default);
        }
        Assert.Equal(full.Stops.Last().CompletedAt,full.WorkCompletedAt); // LOG-32: final delivery commits task completion atomically.
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CommandAsync(seeded.DriverAccount,fullTrip,"finish",null,new ExecutionCommand(full.RowVersion,Guid.NewGuid()),default));
        Assert.Null(full.Handover);Assert.NotNull(full.WorkCompletedAt);Assert.False(full.CanWrite);
        Assert.All(full.Stops,s=>Assert.Equal("Completed",s.Status));
        Assert.Equal("TripStop:"+full.Stops.Last().Id,(await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==fullTrip)).WorkEndSource);
        // Controlled backend load: ten different Drivers, concurrent GPS + Admin reads + actual milestone writes.
        var workloads=new List<(long Actor,long Trip,long Stop,long Version)>();
        for(var i=0;i<10;i++)
        {
            db.ChangeTracker.Clear();var dataSeed=await TripExecutionSeed.CreateAsync(connection);
            var loadDriver=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({dataSeed.DriverAccount},{vehicle},'{dataSeed.Code}-d','Load fixture','090{1000000+i}','{dataSeed.Code}-license','2031-01-01') RETURNING driver_id",connection).ExecuteScalarAsync());
            await new NpgsqlCommand($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{loadDriver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')",connection).ExecuteNonQueryAsync();
            var loadTrip=Convert.ToInt64(await new NpgsqlCommand($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{dataSeed.Code}-t',{dataSeed.Request},'{planned:O}','{planned.AddHours(3):O}') RETURNING trip_id",connection).ExecuteScalarAsync());
            await new NpgsqlCommand($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {loadTrip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={dataSeed.Request}",connection).ExecuteNonQueryAsync();
            var planPreview=await planning.PreviewTripAsync(loadTrip,default);var loadBefore=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==loadTrip);
            await planning.ApplyAsync(loadTrip,new(loadBefore.RowVersion,planPreview.Basis,planned),seeded.Admin,default);
            db.ChangeTracker.Clear();var loadSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==loadTrip);
            await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(loadTrip,loadDriver,seeded.Admin,loadSaved.RowVersion,loadSaved.PlanningBasis!,default);
            db.ChangeTracker.Clear();var loadProgress=await service.ReadAsync(dataSeed.DriverAccount,loadTrip,default);
            loadProgress=await service.CommandAsync(dataSeed.DriverAccount,loadTrip,"start",null,new ExecutionCommand(loadProgress.RowVersion,Guid.NewGuid()),default);
            workloads.Add((dataSeed.DriverAccount,loadTrip,loadProgress.Stops.First(s=>s.Kind=="Pickup").Id,loadProgress.RowVersion));
        }
        var process=System.Diagnostics.Process.GetCurrentProcess();var cpuBefore=process.TotalProcessorTime;var stopwatch=System.Diagnostics.Stopwatch.StartNew();
        using var httpFactory=new TripExecutionApiFactory();
        using var adminHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        adminHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(seeded.Admin));
        var durations=await Task.WhenAll(workloads.Select(async w=>
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            using var driverHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
            driverHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(w.Actor));
            var responses=await Task.WhenAll(driverHttp.PostAsJsonAsync("/api/realtime/location",new DriverLocationRequest(w.Trip,10,106,10,false,DateTimeOffset.UtcNow,Guid.NewGuid())),
                adminHttp.GetAsync($"/api/trip-execution/{w.Trip}"),
                driverHttp.PostAsJsonAsync($"/api/trip-execution/{w.Trip}/stops/{w.Stop}/arrive",new ExecutionCommand(w.Version,Guid.NewGuid())));
            foreach(var response in responses){using(response)Assert.Equal(HttpStatusCode.OK,response.StatusCode);}
            return timer.Elapsed.TotalMilliseconds;
        }));
        stopwatch.Stop();process.Refresh();
        Assert.Equal(10,await db.GpsRealtimeOutbox.CountAsync(o=>o.PublishedAt==null));
        // Active work is retained even when the cleanup evaluation time advances well beyond 24h.
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,DateTimeOffset.UtcNow.AddDays(2),default));
        var publisher=new Publisher();
        var collection=new ServiceCollection();collection.AddDbContext<LogisticsDbContext>(o=>o.UseNpgsql(Connection));collection.AddSingleton<IRealtimeEventPublisher>(publisher);
        await using var provider=collection.BuildServiceProvider();
        var worker=new Logistics.Api.Realtime.GpsRealtimeOutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),new AheadClock(),Microsoft.Extensions.Logging.Abstractions.NullLogger<Logistics.Api.Realtime.GpsRealtimeOutboxWorker>.Instance);
        var drain=System.Diagnostics.Stopwatch.StartNew();for(var i=0;i<10;i++)Assert.True(await worker.ProcessOneAsync(default));drain.Stop();
        Assert.Equal(10,publisher.Count);Assert.Equal(0,await db.GpsRealtimeOutbox.CountAsync(o=>o.PublishedAt==null));
        var metrics=new {drivers=10,operations=30,errors=0,elapsedMs=stopwatch.Elapsed.TotalMilliseconds,
            p50GroupMs=durations.Order().ElementAt(4),p95GroupMs=durations.Max(),cpuMs=(process.TotalProcessorTime-cpuBefore).TotalMilliseconds,
            workingSetBytes=process.WorkingSet64,peakPendingOutbox=10,finalPendingOutbox=0,outboxDrainMs=drain.Elapsed.TotalMilliseconds};
        var metricsJson=System.Text.Json.JsonSerializer.Serialize(metrics);output.WriteLine(metricsJson);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory,"log31-load.json"),metricsJson);
        TripExecutionService NewService(LogisticsDbContext context)=>new(context,TimeProvider.System,Options.Create(new CompanyHandoverOptions{Latitude=10.9m,Longitude=106.7m,VerificationSource="synthetic test only"}),new ExecutionFileStore(Options.Create(new ExecutionStorageOptions{RootPath=storage}),new ContractEvidenceInspector()));
        async Task<ExecutionProgress> Do(string action,long? stop=null,object? input=null)=>await service.CommandAsync(seeded.DriverAccount,secondTrip,action,stop,input??new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        async Task<ExecutionProgress> Cmd(string action,long? stop) => await service.CommandAsync(seeded.DriverAccount,tripId,action,stop,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        async Task Apply(MigrationScript script){await using var tx=await connection.BeginTransactionAsync();await new NpgsqlCommand(script.Sql,connection,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
    }
    private sealed class Routes : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates,CancellationToken ct)=>Task.FromResult(new RouteCalculationResult(1000*(coordinates.Count-1),600*(coordinates.Count-1),coordinates){Legs=Enumerable.Range(1,coordinates.Count-1).Select(_=>new RouteLegResult(1000,600)).ToArray()});
    }
    private static byte[] SmallImage(int color)
    {
        using var b=new SkiaSharp.SKBitmap(2,2);b.Erase(new SkiaSharp.SKColor((uint)(0xff000000+color)));
        using var image=SkiaSharp.SKImage.FromBitmap(b);using var data=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);return data.ToArray();
    }
    private static byte[] LargeImage(int seed)
    {
        using var b=new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(1200,1200,SkiaSharp.SKColorType.Bgra8888,SkiaSharp.SKAlphaType.Opaque));
        var pixels=new byte[b.ByteCount];new Random(seed).NextBytes(pixels);System.Runtime.InteropServices.Marshal.Copy(pixels,0,b.GetPixels(),pixels.Length);
        using var image=SkiaSharp.SKImage.FromBitmap(b);using var data=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);return data.ToArray();
    }
    private sealed class AheadClock : TimeProvider { public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UtcNow.AddSeconds(5); }
    private sealed class MutableClock(DateTimeOffset now):TimeProvider { public DateTimeOffset Now=now; public override DateTimeOffset GetUtcNow()=>Now; }
    private sealed class Publisher : IRealtimeEventPublisher
    {
        public int Count;
        public Task PublishLocationAsync(DriverLocationUpdated update,CancellationToken ct){Interlocked.Increment(ref Count);return Task.CompletedTask;}
        public Task PublishTripStatusAsync(TripStatusUpdated update,CancellationToken ct)=>Task.CompletedTask;
        public Task PublishDriverAssignedAsync(long account,DriverAssigned update,CancellationToken ct)=>Task.CompletedTask;
    }
}
