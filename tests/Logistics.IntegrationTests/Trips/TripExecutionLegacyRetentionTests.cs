using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task LegacyRetentionRequiresActualEndpointProofAndNeverDeletesUnpublishedReferences()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c).ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts=new MigrationCatalog().Scripts;
        foreach(var script in scripts.TakeWhile(s=>!s.Name.Contains("LOG_31")))await Sql(script.Sql);
        var seed=await TripExecutionSeed.CreateAsync(c);
        var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Fixture',1000,100) RETURNING vehicle_type_id");
        var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Legacy fixture','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
        var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
        async Task<(long Trip,long Gps)> Legacy(long request,bool proven)
        {
            var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{Guid.NewGuid().ToString("N")[..20]}',{request},'2030-01-07T07:00:00+07','2030-01-07T08:00:00+07') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={request}");
            // Legacy setup uses its SQL schema, before the new EF columns exist.
            await Sql($"UPDATE trips SET execution_start_at='2030-01-07T07:00:00+07',execution_completion_at='2030-01-07T08:00:00+07',occupied_until='2030-01-07T09:00:00+07',planning_basis=repeat('a',64),planning_snapshot='{{}}'::jsonb WHERE trip_id={trip}");
            await Sql($"INSERT INTO trip_assignments(trip_id,driver_id,is_current,assigned_at) VALUES ({trip},{driver},true,CURRENT_TIMESTAMP-interval '4 days')");
            await Sql($"UPDATE trips SET status='IN_PROGRESS',actual_start_at=CURRENT_TIMESTAMP-interval '3 days' WHERE trip_id={trip}");
            await Sql($"UPDATE trip_assignments SET started_at=CURRENT_TIMESTAMP-interval '3 days'+interval '1 minute' WHERE trip_id={trip}");
            foreach(var kind in new[]{"PICKUP","DELIVERY"})
            {
                await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status) SELECT s.trip_stop_id,l.cargo_lot_id,100,100,100,100,'FULL' FROM trip_stops s JOIN cargo_lots l ON l.request_id={request} WHERE s.trip_id={trip} AND s.stop_type='{kind}'");
                await Sql($"UPDATE trip_stops SET status='COMPLETED',actual_sequence=planned_sequence,arrived_at=CURRENT_TIMESTAMP-interval '2 days'-interval '2 minutes',completed_at=CURRENT_TIMESTAMP-interval '2 days'-CASE WHEN stop_type='PICKUP' THEN interval '1 minute' ELSE interval '0' END WHERE trip_id={trip} AND stop_type='{kind}'");
            }
            if(!proven)await Sql($"UPDATE trip_stops SET arrived_at=NULL WHERE trip_id={trip} AND stop_type='DELIVERY'");
            await Sql($"UPDATE trips SET status='COMPLETED',completed_at=CURRENT_TIMESTAMP-interval '2 days' WHERE trip_id={trip}");
            var gps=await Id($"INSERT INTO gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES ({trip},{driver},10,106,'REAL',CURRENT_TIMESTAMP-interval '3 days',CURRENT_TIMESTAMP-interval '3 days') RETURNING gps_location_id");
            await Sql($"UPDATE trip_assignments SET ended_at=(SELECT completed_at FROM trips WHERE trip_id={trip}),is_current=false WHERE trip_id={trip}");
            return (trip,gps);
        }
        var valid=await Legacy(seed.Request,true);
        var second=await TripExecutionSeed.CreateAsync(c);var invalid=await Legacy(second.Request,false);
        foreach(var script in scripts.SkipWhile(s=>!s.Name.Contains("LOG_31")))await Sql(script.Sql);
        Assert.Equal(true,await new NpgsqlCommand($"SELECT public.has_actual_completion_log30({valid.Trip},{driver})",c).ExecuteScalarAsync());
        Assert.Equal(false,await new NpgsqlCommand($"SELECT public.has_actual_completion_log30({invalid.Trip},{driver})",c).ExecuteScalarAsync());
        await Sql($"INSERT INTO gps_realtime_outbox(gps_location_id,created_at,next_attempt_at) VALUES ({valid.Gps},CURRENT_TIMESTAMP,CURRENT_TIMESTAMP)");
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,DateTimeOffset.UtcNow,default));
        await Sql($"UPDATE gps_realtime_outbox SET published_at=CURRENT_TIMESTAMP WHERE gps_location_id={valid.Gps}");
        var published=await db.GpsRealtimeOutbox.Select(o=>o.PublishedAt!.Value).SingleAsync();
        Assert.Equal((0,0),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1).AddMilliseconds(-1),default));
        Assert.Equal((1,1),await Logistics.Api.Realtime.GpsRetentionWorker.CleanupAsync(db,published.AddHours(1),default));
        Assert.True(await db.GpsLocations.AnyAsync(g=>g.Id==invalid.Gps));Assert.False(await db.GpsLocations.AnyAsync(g=>g.Id==valid.Gps));
        Assert.Equal(4,await db.TripStops.CountAsync());Assert.Equal(2,await db.Trips.CountAsync(t=>t.WorkCompletedAt==null));
    }
}
