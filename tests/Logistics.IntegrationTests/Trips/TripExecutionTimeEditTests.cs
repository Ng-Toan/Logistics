using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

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
