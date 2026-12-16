using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Realtime;
using Logistics.Application.Trips;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Realtime;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Trips;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.Trips;

public sealed class Log31FactAttribute : FactAttribute
{
    public Log31FactAttribute() { if(Environment.GetEnvironmentVariable("LOGISTICS_LOG31_DISPOSABLE")!="1") Skip="Requires the dedicated LOG-31 disposable PostgreSQL container at port 55431."; }
}

[Collection(Logistics.IntegrationTests.Support.Log31PostgreSqlCollection.Name)]
[Trait("Category", "Log31PostgreSql")]
public sealed partial class TripExecutionPostgreSqlTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string Connection=>Logistics.IntegrationTests.Support.Log31PostgreSql.ConnectionString;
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
        var handover=new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,20,0,"undelivered")]);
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

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task PendingCompanyHandoverMustNotBeEvaluatedAsFreeAtPlannedCustomerEnd()
    {
        var cs=Connection;
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        await new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public",c).ExecuteNonQueryAsync();
        foreach(var script in new Logistics.Infrastructure.Persistence.Migrations.MigrationCatalog().Scripts) { await using var tx=await c.BeginTransactionAsync(); await new NpgsqlCommand(script.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync(); }
        var a=await TripExecutionSeed.CreateAsync(c);
        var b=await TripExecutionSeed.CreateAsync(c);
        async Task<long> Scalar(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c).ExecuteNonQueryAsync();
        var v=await Scalar($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{a.Code}-v','{a.Code}-vehicle',1000,100) RETURNING vehicle_type_id");
        var d=await Scalar($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({a.DriverAccount},{v},'{a.Code}-d','Review fixture','{Random.Shared.NextInt64(100000000000,999999999999)}','{a.Code}-license','2031-01-01') RETURNING driver_id");
        var schedule=await Scalar($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) SELECT '{a.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP WHERE NOT EXISTS(SELECT 1 FROM work_schedules WHERE period_start='2030-01-07'); SELECT work_schedule_id FROM work_schedules WHERE period_start='2030-01-07'");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{d},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        async Task<long> Trip(long request,string code,string start,string end)
        {
            var id=await Scalar($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{code}',{request},'{start}','{end}') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {id},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={request}");
            return id;
        }
        var first=await Trip(a.Request,a.Code+"-t","2030-01-07T07:00:00+07","2030-01-07T08:00:00+07");
        var second=await Trip(b.Request,b.Code+"-t","2030-01-07T10:00:00+07","2030-01-07T11:00:00+07");
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(cs).Options);
        var planning=new TripPlanningService(db,new Routes(),TimeProvider.System,TestDepot);
        async Task Apply(long trip,DateTimeOffset start)
        {
            var preview=await planning.PreviewTripAsync(trip,default);
            var t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
            await planning.ApplyAsync(trip,new(t.RowVersion,preview.Basis,start.ToUniversalTime()),a.Admin,default);db.ChangeTracker.Clear();
        }
        await Apply(first,DateTimeOffset.Parse("2030-01-07T07:00:00+07:00"));
        var saved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==first);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(first,d,a.Admin,saved.RowVersion,saved.PlanningBasis!,default);db.ChangeTracker.Clear();
        await Apply(second,DateTimeOffset.Parse("2030-01-07T10:00:00+07:00"));
        var secondSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==second);
        Assert.Equal("Eligible",(await planning.CandidatesAsync(second,default)).Single(x=>x.DriverId==d).Outcome);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(second,d,a.Admin,secondSaved.RowVersion,secondSaved.PlanningBasis!,default);db.ChangeTracker.Clear();
        var oldAssignment=await db.TripAssignments.AsNoTracking().SingleAsync(x=>x.TripId==second&&x.IsCurrent);
        var desired=(await db.TransportRequests.AsNoTracking().SingleAsync(x=>x.Id==b.Request)).RequestedDeliveryAt;
        var replan=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T11:00:00+07:00"),a.Admin,default);
        Assert.Equal("Eligible",replan.Driver.Outcome);
        var change=new AssignedReplanInput(replan.RowVersion,replan.AssignmentId,replan.Plan.Basis,replan.Plan.StartAt!.Value,Guid.NewGuid(),replan.PreviewBasis);
        await planning.ReplanAssignedAsync(second,change,a.Admin,default);
        await planning.ReplanAssignedAsync(second,change,a.Admin,default);db.ChangeTracker.Clear();
        var changed=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==second);
        Assert.Equal(replan.Plan.StartAt,changed.PlannedStartAt);Assert.Equal(replan.Plan.StartAt,changed.ExecutionStartAt);
        Assert.Equal(replan.Plan.CompletionAt,changed.PlannedEndAt);Assert.Equal(replan.Plan.OccupiedUntil,changed.OccupiedUntil);
        Assert.Equal(oldAssignment.Id,(await db.TripAssignments.SingleAsync(x=>x.TripId==second&&x.IsCurrent)).Id);
        Assert.Equal(desired,(await db.TransportRequests.AsNoTracking().SingleAsync(x=>x.Id==b.Request)).RequestedDeliveryAt);
        Assert.Equal(1,await db.AuditLogs.CountAsync(x=>x.EntityId==second&&x.Action=="TRIP_ASSIGNED_REPLANNED"));
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ReplanAssignedAsync(second,change with { CommandId=Guid.NewGuid() },a.Admin,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>planning.PreviewAssignedAsync(second,change.StartAt,a.DriverAccount,default));
        var outside=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T13:45:00+07:00"),a.Admin,default);
        Assert.NotEqual("Eligible",outside.Driver.Outcome);Assert.Contains(outside.Driver.Issues,x=>x.Code=="Shift");
        var overlap=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T07:30:00+07:00"),a.Admin,default);
        Assert.Contains(overlap.Driver.Issues,x=>x.Code=="Overlap");
        await Sql($"UPDATE drivers SET license_expires_at='2029-12-31' WHERE driver_id={d}");
        var expired=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(expired.Driver.Issues,x=>x.Code=="License");
        await Sql($"UPDATE drivers SET license_expires_at='2031-01-01' WHERE driver_id={d}");
        using var httpFactory=new TripExecutionApiFactory(planningRoutes:true);
        using var adminHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        adminHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(a.Admin));
        using var httpPreview=await adminHttp.PostAsJsonAsync($"/api/trips/{second}/assigned-plan-preview",new PlanningInput(change.StartAt.AddMinutes(5)));
        Assert.Equal(HttpStatusCode.OK,httpPreview.StatusCode);
        var httpPlan=(await httpPreview.Content.ReadFromJsonAsync<AssignedReplanPreview>())!;
        using var httpSave=await adminHttp.PutAsJsonAsync($"/api/trips/{second}/assigned-plan",new AssignedReplanInput(httpPlan.RowVersion,httpPlan.AssignmentId,httpPlan.Plan.Basis,httpPlan.Plan.StartAt!.Value,Guid.NewGuid(),httpPlan.PreviewBasis));
        Assert.Equal(HttpStatusCode.OK,httpSave.StatusCode);
        using var driverHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        driverHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(a.DriverAccount));
        var driverRead=await driverHttp.GetFromJsonAsync<ExecutionProgress>($"/api/trip-execution/{second}");
        Assert.Equal(httpPlan.Plan.StartAt,driverRead!.PlannedStartAt);Assert.Equal(httpPlan.Plan.CompletionAt,driverRead.PlannedCompletionAt);
        var currentPreview=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        await Assert.ThrowsAsync<ConflictException>(()=>new TripPlanningService(db,new CompanyConnectionRoute(601),TimeProvider.System,TestDepot)
            .ReplanAssignedAsync(second,new(currentPreview.RowVersion,currentPreview.AssignmentId,currentPreview.Plan.Basis,change.StartAt,Guid.NewGuid(),currentPreview.PreviewBasis),a.Admin,default));
        var racePreview=await planning.PreviewAssignedAsync(first,DateTimeOffset.Parse("2030-01-07T07:15:00+07:00"),a.Admin,default);
        async Task<Exception?> Race(bool start)
        {
            await using var isolated=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(cs).Options);
            try {
                if(start)await NewExecution(isolated).CommandAsync(a.DriverAccount,first,"start",null,new ExecutionCommand(racePreview.RowVersion,Guid.NewGuid()),default);
                else await new TripPlanningService(isolated,new Routes(),TimeProvider.System,TestDepot).ReplanAssignedAsync(first,
                    new(racePreview.RowVersion,racePreview.AssignmentId,racePreview.Plan.Basis,racePreview.Plan.StartAt!.Value,Guid.NewGuid(),racePreview.PreviewBasis),a.Admin,default);
                return null;
            } catch(Exception e){return e;}
        }
        var raced=await Task.WhenAll(Race(true),Race(false));
        Assert.Single(raced,x=>x==null);Assert.Single(raced,x=>x is ConflictException);
        db.ChangeTracker.Clear();var started=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==first);
        if(started.ActualStartAt==null)await NewExecution(db).CommandAsync(a.DriverAccount,first,"start",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
        var lot=await Scalar($"SELECT cargo_lot_id FROM cargo_lots WHERE request_id={a.Request}");
        var pickup=await Scalar($"SELECT trip_stop_id FROM trip_stops WHERE trip_id={first} AND stop_type='PICKUP'");
        var delivery=await Scalar($"SELECT trip_stop_id FROM trip_stops WHERE trip_id={first} AND stop_type='DELIVERY'");
        foreach(var s in new[]{pickup,delivery})
            await Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{s},'review.png','image/png',1,repeat('a',64),'{a.Code}-{s}-fixture-only.bin',{a.DriverAccount})");
        await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status,note) VALUES ({pickup},{lot},100,100,100,100,'FULL','review')");
        await Sql($"UPDATE trip_stops SET status='COMPLETED',arrived_at=CURRENT_TIMESTAMP,service_started_at=CURRENT_TIMESTAMP,completed_at=CURRENT_TIMESTAMP,actual_sequence=1 WHERE trip_stop_id={pickup}");
        await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status,note) VALUES ({delivery},{lot},100,50,100,50,'PARTIAL','50 remain')");
        await Sql($"UPDATE trip_stops SET status='PARTIAL',arrived_at=CURRENT_TIMESTAMP,service_started_at=CURRENT_TIMESTAMP,completed_at=CURRENT_TIMESTAMP,actual_sequence=2 WHERE trip_stop_id={delivery}");
        await Sql($"UPDATE trips SET customer_completed_at=(SELECT max(completed_at) FROM trip_stops WHERE trip_id={first}) WHERE trip_id={first}");
        // All customer stops are done, before company arrival: do not use the old customer endpoint.
        await AssertBlocked();
        await Sql($"INSERT INTO return_handovers(trip_id,driver_id,status,arrived_at,company_address,company_latitude,company_longitude,location_source) VALUES ({first},{d},'PENDING',CURRENT_TIMESTAMP,'Review company',10.9,106.7,'synthetic review only')");
        await AssertBlocked();
        var late=new TripPlanningService(db,new Routes(),new FixedClock(DateTimeOffset.Parse("2030-01-07T09:00:00+07:00")),TestDepot);
        var latePreview=await late.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(latePreview.Driver.Issues,x=>x.Code=="CompanyWorkUnresolved");
        await Assert.ThrowsAsync<BadRequestException>(()=>planning.ReplanAssignedAsync(second,new(latePreview.RowVersion,latePreview.AssignmentId,latePreview.Plan.Basis,change.StartAt,Guid.NewGuid(),latePreview.PreviewBasis),a.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>planning.PreviewAssignedAsync(first,change.StartAt,a.Admin,default));
        var guard=await Assert.ThrowsAsync<PostgresException>(()=>Sql($"INSERT INTO trip_assignments(trip_id,driver_id,is_current) VALUES ({second},{d},true)"));
        Assert.Equal("P3106",guard.SqlState);
        var handoverId=await Scalar($"SELECT return_handover_id FROM return_handovers WHERE trip_id={first}");
        await Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{handoverId},'fixture.png','image/png',1,repeat('a',64),'{a.Code}-handover-fixture-only.bin',{a.DriverAccount})");
        db.ChangeTracker.Clear();
        var execution=NewExecution(db);
        var progress=await execution.ReadAsync(a.DriverAccount,first,default);
        progress=await execution.CommandAsync(a.DriverAccount,first,"handover",null,new HandoverInput(progress.RowVersion,Guid.NewGuid(),[new(lot,50,0,"remainder")]),default);
        Assert.Equal("HandedOver",progress.Handover!.Status);Assert.Null(progress.Handover.ConfirmedAt);
        var ready=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Equal("Eligible",ready.Driver.Outcome);
        // Completion happened now; this candidate is in a new shift in 2030, which starts at depot.
        var connection=Assert.Single(ready.Driver.Connections,x=>x.Direction=="ShiftStart");
        Assert.Equal("DepotShiftStart",connection.TimeBasis);
        Assert.Equal(10.9m,connection.FromLatitude);Assert.Equal(106.7m,connection.FromLongitude);
        var longRoute=new TripPlanningService(db,new CompanyConnectionRoute(),TimeProvider.System,TestDepot);
        var insufficient=await longRoute.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(insufficient.Driver.Issues,x=>x.Code=="ConnectionTime");
        async Task AssertBlocked()
        {
            var p=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
            Assert.NotEqual("Eligible",p.Driver.Outcome);
            Assert.Contains(p.Driver.Issues,x=>x.Code=="CompanyWorkUnresolved");
            Assert.Contains(p.Driver.Connections,x=>x.TripId==first&&x.TimeBasis=="CompanyWorkUnresolved"&&x.FromLatitude==null&&x.DepartureAt==null);
            Assert.Equal(true,await new NpgsqlCommand($"SELECT public.company_work_unresolved({first})",c).ExecuteScalarAsync());
        }
        TripExecutionService NewExecution(LogisticsDbContext context)=>new(context,TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions()),
            new ExecutionFileStore(Microsoft.Extensions.Options.Options.Create(new ExecutionStorageOptions()),new Logistics.Infrastructure.Contracts.ContractEvidenceInspector()));
    }
    private sealed class FixedClock(DateTimeOffset now):TimeProvider { public override DateTimeOffset GetUtcNow()=>now.ToUniversalTime(); }
    private sealed class CompanyConnectionRoute(double normalSeconds=600):IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)
        {
            var seconds=points[0].Latitude==10.9 ? 10_000_000_000d : normalSeconds;
            return Task.FromResult(new RouteCalculationResult(1000,seconds,points){Legs=[new RouteLegResult(1000,seconds)]});
        }
    }
}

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

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task TimeEditInvalidatesEveryPlanFieldAndRequiresNewPlanBeforeAssignment()
    {
        await using var c = await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution", await new NpgsqlCommand("SELECT current_database()", c).ExecuteScalarAsync());
        Assert.Equal("log31_test", await new NpgsqlCommand("SELECT current_user", c).ExecuteScalarAsync());
        async Task Sql(string sql) => await new NpgsqlCommand(sql, c) { CommandTimeout = 90 }.ExecuteNonQueryAsync();
        async Task<long> Id(string sql) => Convert.ToInt64(await new NpgsqlCommand(sql, c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts = new MigrationCatalog().Scripts;
        var upgrade = Assert.Single(scripts, s => s.Name.Contains("depot_chain_and_buffer_policy"));
        var retire = Assert.Single(scripts, s => s.Name.Contains("direct_driver_assignment"));
        foreach (var script in scripts.TakeWhile(s => s != retire)) await Apply(script.Sql);
        var offered = await NewTrip();
        var offerVehicle = await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{offered.Seed.Code}-v','Legacy offer fixture',2500,100) RETURNING vehicle_type_id");
        var offerDriver = await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({offered.Seed.DriverAccount},{offerVehicle},'{offered.Seed.Code}-d','Offer driver','0901234567','{offered.Seed.Code}-l','2031-01-01') RETURNING driver_id");
        await Sql($"INSERT INTO assignment_offers(trip_id,driver_id,status,expires_at,schedule_snapshot) VALUES ({offered.Trip},{offerDriver},'REVOKED',CURRENT_TIMESTAMP+INTERVAL '1 hour','{{}}')");
        foreach (var script in scripts.SkipWhile(s => s != retire).TakeWhile(s => s != upgrade)) await Apply(script.Sql);

        // A genuine pre-upgrade plan: do not disable the policy guard to manufacture policy 1.
        var legacy = await NewTrip();
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00").ToUniversalTime();
        var oldPlan = TripTimeCalculator.Calculate("legacy", [(1, "Pickup", 100m), (2, "Delivery", 100m)],
            [new(1, 2, 1000, 600)], start, null, "fixture") with
        { PolicyVersion = 1, BufferSeconds = 3600, OccupiedUntil = start.AddMinutes(110) };
        await using (var cmd = new NpgsqlCommand($"UPDATE trips SET execution_start_at=@s,execution_completion_at=@e,occupied_until=@o,planning_basis='legacy',planning_snapshot=@p::jsonb WHERE trip_id={legacy.Trip}", c))
        {
            cmd.Parameters.AddWithValue("s", oldPlan.StartAt!);
            cmd.Parameters.AddWithValue("e", oldPlan.CompletionAt!);
            cmd.Parameters.AddWithValue("o", oldPlan.OccupiedUntil!);
            cmd.Parameters.AddWithValue("p", JsonSerializer.Serialize(oldPlan));
            await cmd.ExecuteNonQueryAsync();
        }
        foreach (var script in scripts.SkipWhile(s => s != upgrade)) await Apply(script.Sql);
        await using (var guardDb = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options))
        {
            var management = new TripManagementService(guardDb, TimeProvider.System);
            var row = await guardDb.Trips.AsNoTracking().SingleAsync(t => t.Id == offered.Trip);
            await Assert.ThrowsAsync<ConflictException>(() => management.UpdateTimeAsync(offered.Trip,
                new(start.AddMinutes(30), start.AddHours(3), row.RowVersion), offered.Seed.Admin, default));
            Assert.Equal(1, await guardDb.AssignmentOffers.CountAsync(o => o.TripId == offered.Trip));
            Assert.Equal(row.RowVersion, (await guardDb.Trips.AsNoTracking().SingleAsync(t => t.Id == offered.Trip)).RowVersion);
            Assert.False(await guardDb.AuditLogs.AnyAsync(a => a.EntityId == offered.Trip && a.Action == "TRIP_PLANNED_TIME_UPDATED"));
        }

        long schedule = 0;
        foreach (var policy in new[] { 1, 2, 0 })
        {
            var fixture = policy == 1 ? legacy : await NewTrip();
            var tripId = fixture.Trip;
            var seed = fixture.Seed;
            await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
            var clock = new DepotClock(start.AddHours(-2));
            var planning = new TripPlanningService(db, new Routes(), clock, TestDepot);
            var management = new TripManagementService(db, clock);
            if (policy == 2)
            {
                var preview = await planning.PreviewTripAsync(tripId, default);
                var row = await Read();
                await planning.ApplyAsync(tripId, new(row.RowVersion, preview.Basis, start), seed.Admin, default);
                db.ChangeTracker.Clear();
            }
            var before = await Read();
            Assert.Equal(policy == 0 ? (int?)null : policy, before.PlanningPolicyVersion);
            var request = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == seed.Request);
            var stopIds = await db.TripStops.AsNoTracking().Where(s => s.TripId == tripId).Select(s => s.Id).ToArrayAsync();
            var editedStart = start.AddMinutes(30);
            var input = new UpdateTripTimeRequest(editedStart, editedStart.AddHours(2), before.RowVersion);
            var auditBefore = await AuditCount();

            await Assert.ThrowsAsync<ForbiddenException>(() => management.UpdateTimeAsync(tripId, input, seed.DriverAccount, default));
            db.ChangeTracker.Clear();
            var staff = await Id($"INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('{seed.Code}-staff',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id");
            await Assert.ThrowsAsync<ForbiddenException>(() => management.UpdateTimeAsync(tripId, input, staff, default));
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<ConflictException>(() => management.UpdateTimeAsync(tripId, input with { RowVersion = before.RowVersion + 100 }, seed.Admin, default));
            db.ChangeTracker.Clear();
            Assert.Equal(auditBefore, await AuditCount());
            Assert.Equal(before.PlanningSnapshot, (await Read()).PlanningSnapshot);

            // Fail the audit INSERT after the first SaveChanges; the real PostgreSQL transaction must roll back both.
            await Sql("CREATE FUNCTION public.fail_time_edit_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='TRIP_PLANNED_TIME_UPDATED' THEN RAISE EXCEPTION 'synthetic audit failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER fail_time_edit_audit BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION public.fail_time_edit_audit()");
            try
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => management.UpdateTimeAsync(tripId, input, seed.Admin, default));
            }
            finally { await Sql("DROP TRIGGER fail_time_edit_audit ON audit_logs; DROP FUNCTION public.fail_time_edit_audit()"); }
            db.ChangeTracker.Clear();
            var rolledBack = await Read();
            Assert.Equal(before.RowVersion, rolledBack.RowVersion);
            Assert.Equal(before.PlannedStartAt, rolledBack.PlannedStartAt);
            Assert.Equal(before.PlanningSnapshot, rolledBack.PlanningSnapshot);
            Assert.Equal(before.PlanningPolicyVersion, rolledBack.PlanningPolicyVersion);
            Assert.Equal(auditBefore, await AuditCount());

            using var factory = new TripExecutionApiFactory(planningRoutes: true);
            using var staffEnabled = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
                s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
                    Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }))));
            using var http = staffEnabled.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            foreach (var actor in new[] { seed.DriverAccount, staff })
            {
                http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(actor));
                using var denied = await http.PutAsJsonAsync($"/api/trips/{tripId}/planned-time", input);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
            http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(seed.Admin));
            using var success = await http.PutAsJsonAsync($"/api/trips/{tripId}/planned-time", input);
            Assert.Equal(HttpStatusCode.OK, success.StatusCode);
            var response = (await success.Content.ReadFromJsonAsync<TripDetailResponse>())!;
            var reloaded = (await http.GetFromJsonAsync<TripDetailResponse>($"/api/trips/{tripId}"))!;
            Assert.Equal(response.Trip.RowVersion, reloaded.Trip.RowVersion);
            Assert.True(reloaded.CanEditPlannedTime);
            db.ChangeTracker.Clear();
            var edited = await Read();
            Assert.Equal(editedStart, edited.PlannedStartAt);
            Assert.Equal(input.PlannedEndAt, edited.PlannedEndAt);
            Assert.Null(edited.ExecutionStartAt); Assert.Null(edited.ExecutionCompletionAt);
            Assert.Null(edited.OccupiedUntil); Assert.Null(edited.PlanningBasis);
            Assert.Null(edited.PlanningSnapshot); Assert.Null(edited.PlanningPolicyVersion);
            Assert.True(edited.RowVersion > before.RowVersion);
            Assert.True(response.CanEditPlannedTime);
            Assert.Equal(auditBefore + 1, await AuditCount());
            Assert.Equal(stopIds, await db.TripStops.AsNoTracking().Where(s => s.TripId == tripId).Select(s => s.Id).ToArrayAsync());
            var afterRequest = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == seed.Request);
            Assert.Equal(request.RequestedPickupAt, afterRequest.RequestedPickupAt);
            Assert.Equal(request.RequestedDeliveryAt, afterRequest.RequestedDeliveryAt);
            Assert.False((await planning.ReadTripPlanAsync(tripId, default)).IsCurrent);

            var vehicle = await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Time edit fixture {policy}',2500,100) RETURNING vehicle_type_id");
            var driver = await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Time driver','090123450{policy}','{seed.Code}-l','2031-01-01') RETURNING driver_id");
            if (schedule == 0)
                schedule = await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
            await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
            var assignment = new DirectAssignmentService(db, clock, planning);
            var missingPlan = await Assert.ThrowsAsync<BadRequestException>(() => assignment.AssignAsync(tripId, driver, seed.Admin, edited.RowVersion, before.PlanningBasis ?? "no-plan", default));
            Assert.Contains("kế hoạch", missingPlan.Message, StringComparison.OrdinalIgnoreCase);
            db.ChangeTracker.Clear();
            Assert.False(await db.TripAssignments.AnyAsync(a => a.TripId == tripId));
            var fresh = await planning.PreviewTripAsync(tripId, default);
            await planning.ApplyAsync(tripId, new(edited.RowVersion, fresh.Basis, editedStart), seed.Admin, default);
            db.ChangeTracker.Clear();
            var saved = await Read();
            Assert.Equal(2, saved.PlanningPolicyVersion);
            Assert.Equal(TimeSpan.FromMinutes(30), saved.OccupiedUntil - saved.ExecutionCompletionAt);
            Assert.True((await planning.ReadTripPlanAsync(tripId, default)).IsCurrent);
            var candidate = (await planning.CandidatesAsync(tripId, default)).Single(x => x.DriverId == driver);
            Assert.Equal("Eligible", candidate.Outcome);
            await assignment.AssignAsync(tripId, driver, seed.Admin, saved.RowVersion, saved.PlanningBasis!, candidate.ChainBasis!, default);
            db.ChangeTracker.Clear();
            var assigned = await Read();
            Assert.Equal(driver, assigned.CurrentDriverId);
            await Assert.ThrowsAsync<ConflictException>(() => management.UpdateTimeAsync(tripId, input with { RowVersion = assigned.RowVersion }, seed.Admin, default));
            db.ChangeTracker.Clear();
            Assert.Equal(saved.PlanningSnapshot, (await Read()).PlanningSnapshot);
            Assert.Single(await db.TripAssignments.AsNoTracking().Where(a => a.TripId == tripId).ToArrayAsync());
            Assert.Equal(auditBefore + 1, await AuditCount());
            // Even an unstarted, ended assignment remains history and prevents legacy time edits.
            await Sql($"UPDATE trip_assignments SET is_current=false,ended_at=assigned_at+INTERVAL '1 second' WHERE trip_id={tripId}; UPDATE trips SET status='WAITING_ASSIGNMENT',current_driver_id=NULL WHERE trip_id={tripId}");
            db.ChangeTracker.Clear();
            var historical = await Read();
            await Assert.ThrowsAsync<ConflictException>(() => management.UpdateTimeAsync(tripId, input with { RowVersion = historical.RowVersion }, seed.Admin, default));
            db.ChangeTracker.Clear();
            Assert.Equal(saved.PlanningSnapshot, (await Read()).PlanningSnapshot);
            Assert.Single(await db.TripAssignments.AsNoTracking().Where(a => a.TripId == tripId && !a.IsCurrent).ToArrayAsync());
            Assert.Equal(auditBefore + 1, await AuditCount());
            output.WriteLine($"Policy {policy}: time edit cleared six fields; audit failure rolled back; old plan rejected; replan/assignment succeeded; assigned edit rejected.");

            Task<Logistics.Domain.Entities.Trip> Read() => db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripId);
            Task<int> AuditCount() => db.AuditLogs.CountAsync(a => a.EntityId == tripId && a.Action == "TRIP_PLANNED_TIME_UPDATED");
        }

        async Task<(long Trip, (string Code, long Admin, long DriverAccount, long Request) Seed)> NewTrip()
        {
            var seed = await TripExecutionSeed.CreateAsync(c);
            var trip = await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-t',{seed.Request},'2030-01-07T08:00:00+07') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
            return (trip, seed);
        }
        async Task Apply(string sql)
        {
            await using var tx = await c.BeginTransactionAsync();
            await new NpgsqlCommand(sql, c, tx) { CommandTimeout = 90 }.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
    }
}
