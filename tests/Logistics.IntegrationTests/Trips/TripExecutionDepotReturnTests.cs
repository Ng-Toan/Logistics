using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Data.Common;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task HistoricalReturnSourceStaysBlockedAfterDirectSuccessorCompletes()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var a = await f.AssignAsync(f.Day.AddHours(2));
        f.Clock.Now = f.Day.AddHours(2);
        var finishedA = await f.CompleteAsync(a);
        Assert.True(finishedA.DepotReturn!.CanStart);
        var b = await f.AssignAsync(f.Clock.Now.AddMinutes(20));
        var direct = await f.Db.TripAssignments.AsNoTracking().SingleAsync(x => x.TripId == b);
        Assert.Equal("Direct", direct.ConnectionMode);
        Assert.Equal(a, direct.ConnectionSourceTripId);
        f.Clock.Now = f.Clock.Now.AddMinutes(20);
        await f.CommandAsync(b, "start");
        var duringB = await f.Service.ReadAsync(f.DriverAccount, a, default);
        Assert.False(duringB.DepotReturn!.CanStart);
        Assert.Contains("nguồn", duringB.DepotReturn.UnavailableReason!);
        await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(a, "depot-return-start"));
        await f.CompleteAsync(b, started: true);
        Assert.False(await f.Db.TripAssignments.AnyAsync(x => x.IsCurrent));
        f.Db.ChangeTracker.Clear();
        var old = await f.Service.ReadAsync(f.DriverAccount, a, default);
        var error = await Record.ExceptionAsync(() => f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null,
            new ExecutionCommand(old.RowVersion, Guid.NewGuid()), default));
        output.WriteLine($"A={a}, B={b}; all assignments ended; A.CanStart={old.DepotReturn!.CanStart}; start outcome={error?.GetType().Name ?? "SAVED"}");
        Assert.IsType<ConflictException>(error);
        Assert.False(old.DepotReturn.CanStart);
        Assert.Contains("nguồn", old.DepotReturn.UnavailableReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True((await f.Service.ReadAsync(f.DriverAccount, b, default)).DepotReturn!.CanStart);
        Assert.Equal("P3109", (await f.TrySqlReturnAsync(a))!.SqlState);
        Assert.Null(await f.TrySqlReturnAsync(b));
        using var factory = new TripExecutionApiFactory(planningRoutes: true);
        using var http = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.DriverAccount));
        var apiOld = (await http.GetFromJsonAsync<ExecutionProgress>($"/api/trip-execution/{a}"))!;
        Assert.False(apiOld.DepotReturn!.CanStart); Assert.False(apiOld.DepotReturn.CanConfirm);
        using var refused = await http.PostAsJsonAsync($"/api/trip-execution/{a}/depot-return-start", new ExecutionCommand(apiOld.RowVersion, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var problem = System.Text.Json.JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        Assert.Contains("nguồn", problem.RootElement.GetProperty("detail").GetString()!);
        var latest = (await http.GetFromJsonAsync<ExecutionProgress>($"/api/trip-execution/{b}"))!;
        using var allowed = await http.PostAsJsonAsync($"/api/trip-execution/{b}/depot-return-start", new ExecutionCommand(latest.RowVersion, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(0, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_START"));
    }

    [Log31Fact]
    public async Task HistoricalReturnSourceUpgradePreservesWorkAndClosesSqlBypass()
    {
        await using var f = await ReturnSourceFixture.CreateAsync(beforeForward: true);
        var a = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2);
        await f.CompleteAsync(a);
        var b = await f.AssignAsync(f.Clock.Now.AddMinutes(20)); f.Clock.Now += TimeSpan.FromMinutes(20);
        await f.CompleteAsync(b);
        var before = await f.Db.Trips.AsNoTracking().OrderBy(t => t.Id).Select(t => new { t.Id, t.WorkCompletedAt, t.WorkEndSource, t.RowVersion }).ToArrayAsync();
        Assert.Null(await f.TrySqlReturnAsync(a)); // Old guard really accepts this write; transaction rolls it back.
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s => s.Name.Contains("current_depot_return_source")));
        Assert.Equal(before, await f.Db.Trips.AsNoTracking().OrderBy(t => t.Id).Select(t => new { t.Id, t.WorkCompletedAt, t.WorkEndSource, t.RowVersion }).ToArrayAsync());
        Assert.Equal("P3109", (await f.TrySqlReturnAsync(a))!.SqlState);
        Assert.Null(await f.TrySqlReturnAsync(b));
        output.WriteLine("Upgrade: old SQL guard accepted historical A; new guard rejects A and allows B; no work evidence rewritten.");
    }

    [Log31Fact]
    public async Task SavedReturnRetainsOriginAndFutureViaDepotDoesNotReplaceActualWork()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var a = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2);
        var completed = await f.CompleteAsync(a);
        var b = await f.AssignAsync(f.Clock.Now.AddHours(3));
        Assert.Equal("ViaDepot", (await f.Db.TripAssignments.AsNoTracking().SingleAsync(x => x.TripId == b)).ConnectionMode);
        var ready = await f.Service.ReadAsync(f.DriverAccount, a, default);
        Assert.True(ready.DepotReturn!.CanStart);
        Assert.Null(await f.TrySqlReturnAsync(a));
        await Assert.ThrowsAsync<ConflictException>(() => f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null, new ExecutionCommand(ready.RowVersion - 1, Guid.NewGuid()), default));
        var command = new ExecutionCommand(ready.RowVersion, Guid.NewGuid());
        var started = await f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null, command, default);
        var replay = await f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null, command, default);
        Assert.Equal(started.RowVersion, replay.RowVersion);
        await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(a, "depot-return-start"));
        await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(b, "start"));
        await using (var tx = await f.Connection.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => f.Sql($"UPDATE trips SET actual_start_at='{f.Clock.Now:O}' WHERE trip_id={b}"));
            Assert.Equal("P3109", error.SqlState); await tx.RollbackAsync();
        }
        var other = await TripExecutionSeed.CreateAsync(f.Connection);
        var staff = await f.Id($"INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('{other.Code}-staff',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id");
        foreach (var actor in new[] { f.Admin, staff })
            await Assert.ThrowsAsync<ForbiddenException>(() => f.Service.CommandAsync(actor, a, "depot-return-confirm", null, new ExecutionCommand(started.RowVersion, Guid.NewGuid()), default));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.CommandAsync(other.DriverAccount, a, "depot-return-confirm", null, new ExecutionCommand(started.RowVersion, Guid.NewGuid()), default));
        using var factory = new TripExecutionApiFactory(planningRoutes: true);
        using var enabled = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton<IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }))));
        using var http = enabled.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        foreach (var actor in new[] { f.Admin, staff, other.DriverAccount })
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(actor));
            using var denied = await http.PostAsJsonAsync($"/api/trip-execution/{a}/depot-return-confirm", new ExecutionCommand(started.RowVersion, Guid.NewGuid()));
            Assert.Equal(actor == other.DriverAccount ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, denied.StatusCode);
        }
        f.Clock.Now = started.DepotReturn!.EstimatedAt!.Value.AddMinutes(5);
        var elapsed = await f.Service.ReadAsync(f.DriverAccount, a, default);
        Assert.Null(elapsed.DepotReturn!.ReturnedAt); Assert.True(elapsed.DepotReturn.CanConfirm);
        f.Routes.BeforeRoute = () => throw new InvalidOperationException("Confirmation must use the saved route.");
        var confirm = new ExecutionCommand(elapsed.RowVersion, Guid.NewGuid());
        var returned = await f.Service.CommandAsync(f.DriverAccount, a, "depot-return-confirm", null, confirm, default);
        Assert.Equal(f.Clock.Now, returned.DepotReturn!.ReturnedAt);
        Assert.Equal(started.DepotReturn.StartedAt, returned.DepotReturn.StartedAt);
        Assert.Equal(started.DepotReturn.EstimatedAt, returned.DepotReturn.EstimatedAt);
        Assert.Equal(completed.WorkCompletedAt, returned.WorkCompletedAt);
        f.Routes.BeforeRoute = null;
        await f.CompleteAsync(b);
        // Exact replay remains a replay even after newer work; a new command on A does not start a second return.
        await f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null, command, default);
        await f.Service.CommandAsync(f.DriverAccount, a, "depot-return-confirm", null, confirm, default);
        await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(a, "depot-return-start"));
        Assert.True((await f.Service.ReadAsync(f.DriverAccount, b, default)).DepotReturn!.CanStart);
        Assert.Equal(1, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_START"));
        Assert.Equal(1, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_CONFIRM"));
    }

    [Log31Fact]
    public async Task HistoricalReturnSourceWithEqualActualMilestonesIsAmbiguous()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var a = await f.AssignAsync(f.Day.AddHours(2));
        f.Clock.Now = f.Day.AddHours(2);
        // A frozen, valid injected clock yields tied actual milestones through real commands.
        // Neither IDs nor creation/assignment order may break this ambiguity.
        await f.CompleteAsync(a, advanceClock: false);
        var b = await f.AssignAsync(f.Clock.Now.AddMinutes(20));
        await f.CompleteAsync(b, advanceClock: false);
        foreach (var trip in new[] { a, b })
        {
            f.Db.ChangeTracker.Clear();
            Assert.False((await f.Service.ReadAsync(f.DriverAccount, trip, default)).DepotReturn!.CanStart);
            await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(trip, "depot-return-start"));
            Assert.Equal("P3109", (await f.TrySqlReturnAsync(trip))!.SqlState);
        }
    }

    private sealed class ReturnSourceRoutes : IRoutingService
    {
        public Func<Task>? BeforeRoute;
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            var hook = BeforeRoute; BeforeRoute = null;
            if (hook is not null) await hook();
            var seconds = points.Any(x => x.Latitude == 10.9) ? 3600d : 600d;
            return new(1000, seconds, points) { Legs = [new(1000, seconds)] };
        }
    }

    [Log31Fact]
    public async Task HistoricalReturnSourceIsRecheckedAfterRoutingWhileSuccessorCompletes()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (a, b) = await f.ViaDepotPairAsync();
        var ready = await f.Service.ReadAsync(f.DriverAccount, a, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The provider must stay suspended until the competing commands finish.
        // Their completion signal, rather than an independent wall-clock deadline,
        // defines this interleaving; finally releases and drains the pending call.
        f.Routes.BeforeRoute = async () => { Assert.Null(f.Db.Database.CurrentTransaction); entered.SetResult(); await release.Task; };
        var pending = f.Service.CommandAsync(f.DriverAccount, a, "depot-return-start", null, new ExecutionCommand(ready.RowVersion, Guid.NewGuid()), default);
        Exception? error = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var side = SourceContext();
            f.Clock.Now += TimeSpan.FromMinutes(10);
            await f.CompleteAsync(b, context: side);
        }
        finally
        {
            release.TrySetResult();
            error = await Record.ExceptionAsync(() => pending);
        }
        Assert.IsType<ConflictException>(error); Assert.Contains("nguồn", error!.Message);
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == a)).DepotReturnStartedAt);
        Assert.Equal(0, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_START"));
    }

    [Log31Fact]
    public async Task HistoricalReturnSourceIsRecheckedAfterWaitingForDriverLock()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (a, b) = await f.ViaDepotPairAsync();
        var ready = await f.Service.ReadAsync(f.DriverAccount, a, default);
        var gate = new SourceSaveGate(); var observer = new SourceLockObserver();
        await using var bDb = SourceContext(gate);
        await using var returnDb = SourceContext(observer);
        var starting = f.CommandAsync(b, "start", context: bDb);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var returning = f.NewService(returnDb).CommandAsync(f.DriverAccount, a, "depot-return-start", null, new ExecutionCommand(ready.RowVersion, Guid.NewGuid()), default);
        try { await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { gate.Release.TrySetResult(); }
        await starting;
        Assert.IsType<ConflictException>(await Record.ExceptionAsync(() => returning));
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == a)).DepotReturnStartedAt);
        Assert.Equal(0, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_START"));
    }

    [Log31Fact]
    public async Task SavedReturnWinningDriverLockPreventsSuccessorDeparture()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var (a, b) = await f.ViaDepotPairAsync();
        var ready = await f.Service.ReadAsync(f.DriverAccount, a, default);
        var gate = new SourceSaveGate(); var observer = new SourceLockObserver();
        await using var returnDb = SourceContext(gate);
        await using var bDb = SourceContext(observer);
        var returning = f.NewService(returnDb).CommandAsync(f.DriverAccount, a, "depot-return-start", null, new ExecutionCommand(ready.RowVersion, Guid.NewGuid()), default);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var starting = f.CommandAsync(b, "start", context: bDb);
        try { await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { gate.Release.TrySetResult(); }
        Assert.NotNull((await returning).DepotReturn!.StartedAt);
        Assert.IsType<ConflictException>(await Record.ExceptionAsync(() => starting));
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == b)).ActualStartAt);
        Assert.Equal(1, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_DEPOT_RETURN_START"));
    }

    private static LogisticsDbContext SourceContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(interceptors).Options);
    private sealed class SourceSaveGate : SaveChangesInterceptor
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            Entered.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); return result;
        }
    }
    private sealed class SourceLockObserver : DbCommandInterceptor
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FOR UPDATE OF d", StringComparison.Ordinal)) Entered.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    // Explicit pre-LOG-37 schema adapter for upgrade fixtures that deliberately stop the catalog
    // before LOG-37 adds request_stops.handling_provider and quotations.route_price_basis.
    // Current-schema fixtures and upgraded contexts always use the full LogisticsDbContext model.
    private class LegacyPreLog37Model(Microsoft.EntityFrameworkCore.Infrastructure.ModelCustomizerDependencies dependencies)
        : Microsoft.EntityFrameworkCore.Infrastructure.ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder builder, DbContext context)
        {
            base.Customize(builder, context);
            builder.Entity<Logistics.Domain.Entities.RequestStop>().Ignore(s => s.HandlingProvider);
            builder.Entity<Logistics.Domain.Entities.Quotation>().Ignore(q => q.RoutePriceBasisJson);
        }
    }

    private sealed class ReturnSourceFixture : IAsyncDisposable
    {
        private bool _legacyPreLog37;
        public NpgsqlConnection Connection = null!;
        public readonly Logistics.IntegrationTests.Support.LegacyFulfillmentCommands LegacyProgress =
            new() { BeforeLog40 = true, BeforeLog42 = true };
        public LogisticsDbContext Db = null!;
        public DepotClock Clock = null!;
        public ReturnSourceRoutes Routes = new();
        public TripExecutionService Service => NewService(Db);
        public TripPlanningService Planning => new(Db, Routes, Clock, TestDepot);
        public DateTimeOffset Day;
        public long Admin, DriverAccount, Driver, Schedule;
        private LogisticsDbContext CreateDb()
        {
            var options = new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(LegacyProgress);
            if (_legacyPreLog37)
                options.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer, LegacyPreLog37Model>();
            return new(options.Options);
        }
        public TripExecutionService NewService(LogisticsDbContext db, ReturnSourceRoutes? routes = null) =>
            new(db, Clock, TestDepot, new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()), routes ?? Routes);
        public async Task Sql(string sql) => await new NpgsqlCommand(sql, Connection) { CommandTimeout = 90 }.ExecuteNonQueryAsync();
        public async Task<long> Id(string sql) => Convert.ToInt64(await new NpgsqlCommand(sql, Connection).ExecuteScalarAsync());
        public static async Task<ReturnSourceFixture> CreateAsync(bool beforeForward = false, bool futurePlans = false, bool beforeSimulation = false,bool beforeOperations=false, bool beforeRemainder=false, bool precisionDatabase=false,bool beforeWarehouseBalance=false,bool beforeFulfillment=false,bool beforeDispatched=false, bool beforeLog35=false,bool beforeLog39=false,bool beforeAdminHandover=false)
        {
            var f = new ReturnSourceFixture { Connection = precisionDatabase
                ? await Logistics.IntegrationTests.Support.DepotPrecisionPostgreSql.OpenVerifiedAsync()
                : await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync() };
            Assert.Equal("test_log31_execution", await new NpgsqlCommand("SELECT current_database()", f.Connection).ExecuteScalarAsync());
            Assert.Equal("log31_test", await new NpgsqlCommand("SELECT current_user", f.Connection).ExecuteScalarAsync());
            await f.Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
            foreach (var script in new MigrationCatalog().Scripts.TakeWhile(s => (!beforeForward || !s.Name.Contains("current_depot_return_source"))
                && (!beforeSimulation || !s.Name.Contains("LOG_32")) && (!beforeOperations || !s.Name.Contains("LOG_33"))
                && (!beforeRemainder || !s.Name.Contains("cargo_remainder_consistency"))
                && (!beforeWarehouseBalance || !s.Name.Contains("warehouse_reservation_balance"))
                && (!beforeFulfillment || !s.Name.Contains("service_fulfillment"))
                && (!beforeDispatched || !s.Name.Contains("request_dispatched_status"))
                && (!beforeLog35 || !s.Name.Contains("LOG_35_incident_reporting"))
                && (!beforeLog39 || !s.Name.Contains("LOG_39_incident_failed_trip"))
                && (!beforeAdminHandover||!s.Name.Contains("LOG_39_admin_failed_handover"))))
                await f.ApplyAsync(script);
            f._legacyPreLog37 = beforeForward || beforeSimulation || beforeOperations || beforeRemainder
                || beforeWarehouseBalance || beforeFulfillment || beforeDispatched || beforeLog35;
            f.LegacyProgress.Enabled=beforeForward||beforeSimulation||beforeOperations||beforeRemainder||beforeWarehouseBalance||beforeFulfillment;
            f.Db = f.CreateDb();
            var date = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(-2);
            while (date.DayOfWeek == DayOfWeek.Sunday) date = date.AddDays(-1);
            if (futurePlans)
            {
                date = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(3);
                while (date.DayOfWeek == DayOfWeek.Sunday) date = date.AddDays(1);
            }
            f.Day = new DateTimeOffset(date.ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7)).ToUniversalTime();
            f.Clock = new(f.Day);
            var seed = await TripExecutionSeed.CreateAsync(f.Connection);
            f.Admin = seed.Admin; f.DriverAccount = seed.DriverAccount;
            // Daytime execution fixtures must use a vehicle below the night-only threshold.
            var vehicle = await f.Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Return source fixture',1000,100) RETURNING vehicle_type_id");
            f.Driver = await f.Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Source driver','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
            var monday = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
            f.Schedule = await f.Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','{monday:yyyy-MM-dd}','{monday.AddDays(6):yyyy-MM-dd}','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
            await f.Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({f.Schedule},{f.Driver},'SHIFT','MORNING','{date:yyyy-MM-dd}T06:00:00+07','{date:yyyy-MM-dd}T14:00:00+07')");
            return f;
        }
        public async Task<long> AssignAsync(DateTimeOffset start, bool twoLots = false,int manifestQuantity=100,bool officialPdf=false,decimal contractTotal=100m)
        {
            var seed = await TripExecutionSeed.CreateAsync(Connection,officialPdf,contractTotal);
            if(manifestQuantity!=100)await Sql($"UPDATE cargo_lots SET quantity={manifestQuantity},weight_kg={manifestQuantity} WHERE request_id={seed.Request}");
            if (twoLots)
                await Sql($"INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) SELECT request_id,pickup_stop_id,delivery_stop_id,cargo_code||'-2',cargo_name,quantity,unit,weight_kg,volume_m3 FROM cargo_lots WHERE request_id={seed.Request}");
            var trip = await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-t',{seed.Request},'{start:O}') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
            Db.ChangeTracker.Clear();
            var row = await Db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
            var plan = await Planning.PreviewTripAsync(trip, default);
            await Planning.ApplyAsync(trip, new(row.RowVersion, plan.Basis, start), Admin, default);
            Db.ChangeTracker.Clear();
            row = await Db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
            var candidate = (await Planning.CandidatesAsync(trip, default)).Single(d => d.DriverId == Driver);
            Assert.Equal("Eligible", candidate.Outcome);
            await new DirectAssignmentService(Db, Clock, Planning).AssignAsync(trip, Driver, Admin, row.RowVersion, row.PlanningBasis!, candidate.ChainBasis!, default);
            Db.ChangeTracker.Clear();
            return trip;
        }
        public async Task<(long A, long B)> ViaDepotPairAsync()
        {
            var a = await AssignAsync(Day.AddHours(2)); Clock.Now = Day.AddHours(2);
            await CompleteAsync(a);
            var b = await AssignAsync(Clock.Now.AddHours(3));
            Assert.Equal("ViaDepot", (await Db.TripAssignments.AsNoTracking().SingleAsync(x => x.TripId == b)).ConnectionMode);
            return (a, b);
        }
        public async Task ApplyAsync(MigrationScript script)
        {
            await using var tx = await Connection.BeginTransactionAsync();
            await new NpgsqlCommand(script.Sql, Connection, tx) { CommandTimeout = 90 }.ExecuteNonQueryAsync();
            await tx.CommitAsync();
            if(script.Name.Contains("service_fulfillment",StringComparison.Ordinal))LegacyProgress.Enabled=false;
            if (script.Name.Contains("LOG_40_regular_customer_workflow", StringComparison.Ordinal)) LegacyProgress.BeforeLog40 = false;
            if (script.Name.Contains("LOG_42_system_settings", StringComparison.Ordinal)) LegacyProgress.BeforeLog42 = false;
        }
        public async Task<PostgresException?> TrySqlReturnAsync(long trip)
        {
            await using var tx = await Connection.BeginTransactionAsync();
            try
            {
                await Sql($"UPDATE trips SET depot_return_driver_id={Driver},depot_return_started_at='{Clock.Now:O}',depot_return_estimated_at='{Clock.Now.AddHours(1):O}',depot_return_route_seconds=3600,depot_latitude=10.9,depot_longitude=106.7,depot_location_source='synthetic return regression only' WHERE trip_id={trip}");
                return null;
            }
            catch (PostgresException ex) { return ex; }
            finally { await tx.RollbackAsync(); }
        }
        public async Task<ExecutionProgress> CommandAsync(long trip, string action, long? stop = null, LogisticsDbContext? context = null)
        {
            context ??= Db;
            context.ChangeTracker.Clear();
            var service = NewService(context);
            var p = await service.ReadAsync(DriverAccount, trip, default);
            return await service.CommandAsync(DriverAccount, trip, action, stop, new ExecutionCommand(p.RowVersion, Guid.NewGuid()), default);
        }
        public async Task<ExecutionProgress> CompleteAsync(long trip, bool started = false, bool advanceClock = true, LogisticsDbContext? context = null, bool finish = true)
        {
            var service = NewService(context ?? Db);
            var p = started ? await service.ReadAsync(DriverAccount, trip, default) : await CommandAsync(trip, "start", context: context);
            Tick(); p = await CommandAsync(trip, "arrive", p.Stops[0].Id, context);
            Tick(); p = await CommandAsync(trip, "service", p.Stops[0].Id, context);
            Tick();
            // Genuine failed pickup -> justified zero delivery -> finish; no fabricated arrival/evidence.
            p = await service.CommandAsync(DriverAccount, trip, "result", p.Stops[0].Id,
                new StopResultInput(p.RowVersion, Guid.NewGuid(), [new(p.Stops[0].Cargo[0].Id, 0, 0, "No cargo at source")]), default);
            Tick();
            p = await service.CommandAsync(DriverAccount, trip, "result", p.Stops[1].Id,
                new StopResultInput(p.RowVersion, Guid.NewGuid(), [new(p.Stops[1].Cargo[0].Id, 0, 0, "Nothing collected")], true), default);
            Tick();
            return finish ? await CommandAsync(trip, "finish", context: context) : p;
            void Tick() { if (advanceClock) Clock.Now += TimeSpan.FromMinutes(1); }
        }
        public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await Connection.DisposeAsync(); }
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task DepotPolicyUpgradeShiftOriginAndManualReturnPreserveWorkEvidence()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        Assert.Equal("log31_test",await new NpgsqlCommand("SELECT current_user",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=90}.ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts=new MigrationCatalog().Scripts;
        var upgrade=Assert.Single(scripts,s=>s.Name.Contains("depot_chain_and_buffer_policy"));
        foreach(var s in scripts.TakeWhile(s=>s!=upgrade))await Apply(s.Sql);
        var seed=await TripExecutionSeed.CreateAsync(c);
        var day=DateTimeOffset.Parse("2030-01-07T06:00:00+07:00").ToUniversalTime();
        var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-t',{seed.Request},'{day.AddHours(2):O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
        var historic=TripTimeCalculator.Calculate("legacy-manifest",[(1,"Pickup",100m),(2,"Delivery",100m)],
            [new(1,2,1000,600)],day.AddHours(2),null,"fixture") with { PolicyVersion=1,BufferSeconds=3600,OccupiedUntil=day.AddHours(2).AddMinutes(110) };
        await using(var cmd=new NpgsqlCommand($"UPDATE trips SET execution_start_at=@start,execution_completion_at=@finish,occupied_until=@occupied,planning_basis='legacy-manifest',planning_snapshot=@snapshot::jsonb WHERE trip_id={trip}",c))
        {
            cmd.Parameters.AddWithValue("start",historic.StartAt!);cmd.Parameters.AddWithValue("finish",historic.CompletionAt!);
            cmd.Parameters.AddWithValue("occupied",historic.OccupiedUntil!);cmd.Parameters.AddWithValue("snapshot",JsonSerializer.Serialize(historic));
            await cmd.ExecuteNonQueryAsync();
        }
        foreach(var s in scripts.SkipWhile(s=>s!=upgrade))await Apply(s.Sql);
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
        var clock=new DepotClock(day);var routes=new DepotRoutes();
        var planning=new TripPlanningService(db,routes,clock,TestDepot);
        var old=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(1,old.PlanningPolicyVersion);Assert.Equal(historic.OccupiedUntil,old.OccupiedUntil);
        Assert.Null(old.DepotReturnStartedAt);Assert.False((await planning.ReadTripPlanAsync(trip,default)).IsCurrent);
        var legacyError=await Assert.ThrowsAsync<PostgresException>(()=>Sql($"UPDATE trips SET execution_start_at=execution_start_at+INTERVAL '1 minute',execution_completion_at=execution_completion_at+INTERVAL '1 minute',occupied_until=occupied_until+INTERVAL '1 minute' WHERE trip_id={trip}"));
        Assert.Equal("P3108",legacyError.SqlState);
        var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Depot fixture',1000,100) RETURNING vehicle_type_id");
        var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Depot driver','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
        var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        var early=(await planning.RequestCandidatesAsync(seed.Request,day.AddMinutes(30),default)).Single();
        Assert.Equal("Ineligible",early.Outcome);Assert.Equal(1800,Assert.Single(early.Connections,x=>x.Direction=="ShiftStart").ShortfallSeconds);
        Assert.Equal("Eligible",(await planning.RequestCandidatesAsync(seed.Request,day.AddHours(1),default)).Single().Outcome);
        var plan=await planning.PreviewTripAsync(trip,default);
        await planning.ApplyAsync(trip,new(old.RowVersion,plan.Basis,day.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        var saved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(2,saved.PlanningPolicyVersion);Assert.Equal(1800,(saved.OccupiedUntil-saved.ExecutionCompletionAt)!.Value.TotalSeconds);
        var executionDate=DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(-2);
        while(executionDate.DayOfWeek==DayOfWeek.Sunday)executionDate=executionDate.AddDays(-1);
        var executionAt=new DateTimeOffset(executionDate.ToDateTime(new TimeOnly(6,10)),TimeSpan.FromHours(7)).ToUniversalTime();
        // An injected historical clock keeps SQL's no-future-evidence protection and avoids wall-clock/shift-boundary flakes.
        await new DirectAssignmentService(db,new DepotClock(executionAt.AddMinutes(-10)),planning).AssignAsync(trip,driver,seed.Admin,saved.RowVersion,saved.PlanningBasis!,default);db.ChangeTracker.Clear();
        var service=new TripExecutionService(db,clock,TestDepot,new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),routes);
        var p=await service.ReadAsync(seed.DriverAccount,trip,default);
        Assert.False(p.DepotReturn!.CanStart);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seed.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        clock.Now=executionAt;p=await Cmd("start");p=await Cmd("arrive",p.Stops[0].Id);p=await Cmd("service",p.Stops[0].Id);
        var lot=p.Stops[0].Cargo[0].Id;
        p=await service.CommandAsync(seed.DriverAccount,trip,"result",p.Stops[0].Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,0,0,"No cargo at source")]),default);
        p=await service.CommandAsync(seed.DriverAccount,trip,"result",p.Stops[1].Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,0,0,"No cargo")],true),default);
        p=await Cmd("finish");var work=p.WorkCompletedAt;Assert.True(p.DepotReturn!.CanStart);Assert.False(p.CanWrite);
        Assert.Null((await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).CurrentDriverId);
        Assert.False((await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==trip)).IsCurrent);
        // Real PostgreSQL race: assignment prepares a direct connection, then return starts
        // before assignment acquires its driver lock. The stale assignment must roll back.
        var b=await TripExecutionSeed.CreateAsync(c);
        var localDate=executionDate;
        var monday=localDate.AddDays(-(((int)localDate.DayOfWeek+6)%7));
        var currentSchedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{b.Code}-s','{monday:yyyy-MM-dd}','{monday.AddDays(6):yyyy-MM-dd}','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({currentSchedule},{driver},'SHIFT','MORNING','{localDate:yyyy-MM-dd}T06:00:00+07','{localDate:yyyy-MM-dd}T14:00:00+07')");
        var nextStart=clock.Now.AddMinutes(20);
        var next=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{b.Code}-t',{b.Request},'{nextStart:O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {next},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={b.Request}");
        var nextPlan=await planning.PreviewTripAsync(next,default);var nextTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        await planning.ApplyAsync(next,new(nextTrip.RowVersion,nextPlan.Basis,nextStart),seed.Admin,default);db.ChangeTracker.Clear();
        nextTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var routeEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racingRoutes=new DepotRoutes { BeforeNextRoute=async()=>{routeEntered.SetResult();await releaseRoute.Task;} };
        var assignTask=Task.Run(async()=> {
            await using var side=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            try {
                await new DirectAssignmentService(side,clock,new TripPlanningService(side,racingRoutes,clock,TestDepot))
                    .AssignAsync(next,driver,seed.Admin,nextTrip.RowVersion,nextTrip.PlanningBasis!,default);
                return (Exception?)null;
            } catch(Exception ex) {return ex;}
        });
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Now=executionAt.AddMinutes(1);var returnStart=clock.Now;
        var startCommand=new ExecutionCommand(p.RowVersion,Guid.NewGuid());
        try {p=await service.CommandAsync(seed.DriverAccount,trip,"depot-return-start",null,startCommand,default);}
        finally {releaseRoute.TrySetResult();}
        Assert.IsType<ConflictException>(await assignTask.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(0,await db.TripAssignments.CountAsync(a=>a.TripId==next));
        Assert.Equal(returnStart.AddMinutes(40),p.DepotReturn!.EstimatedAt);Assert.Null(p.DepotReturn.ReturnedAt);Assert.True(p.DepotReturn.CanConfirm);
        var version=p.RowVersion;
        p=await service.CommandAsync(seed.DriverAccount,trip,"depot-return-start",null,startCommand,default);Assert.Equal(version,p.RowVersion);
        await Assert.ThrowsAsync<ConflictException>(()=>Cmd("depot-return-start"));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CommandAsync(seed.Admin,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seed.DriverAccount,trip,"depot-return-confirm",null,startCommand with {CommandId=Guid.NewGuid()},default));
        routes.DepotSeconds=1800;planning=new TripPlanningService(db,routes,clock,TestDepot);
        var future=(await planning.RequestCandidatesAsync(seed.Request,returnStart.AddMinutes(70),default)).Single();
        var connection=Assert.Single(future.Connections,x=>x.Direction=="Previous");
        Assert.Equal("ReturningEstimated",connection.TimeBasis);Assert.Equal("FromDepot",connection.Mode);
        Assert.Equal(1800,connection.TravelSeconds);Assert.Equal(returnStart.AddMinutes(40),connection.DepotArrivalAt);
        var nextSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var revised=await planning.CalculateAsync(await planning.LoadAsync(b.Request,next,default),returnStart.AddHours(2),default);
        await planning.ApplyAsync(next,new(nextSaved.RowVersion,revised.Basis,returnStart.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        nextSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var nextCandidate=(await planning.CandidatesAsync(next,default)).Single();Assert.Equal("Eligible",nextCandidate.Outcome);
        await new DirectAssignmentService(db,clock,planning).AssignAsync(next,driver,seed.Admin,nextSaved.RowVersion,nextSaved.PlanningBasis!,nextCandidate.ChainBasis!,default);
        db.ChangeTracker.Clear();
        var staleReturnPreview=await planning.PreviewAssignedAsync(next,returnStart.AddHours(3),seed.Admin,default);
        clock.Now=returnStart.AddHours(1);var elapsed=(await planning.RequestCandidatesAsync(seed.Request,returnStart.AddMinutes(80),default)).Single();
        Assert.Contains(elapsed.Connections,x=>x.Direction=="Previous"&&x.Outcome=="Failed"&&x.TimeBasis=="ReturningEstimated");
        Assert.Null((await service.ReadAsync(seed.DriverAccount,trip,default)).DepotReturn!.ReturnedAt);
        clock.Now=returnStart.AddMinutes(45);p=await Cmd("depot-return-confirm");Assert.Equal(clock.Now,p.DepotReturn!.ReturnedAt);Assert.Equal(work,p.WorkCompletedAt);
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ReplanAssignedAsync(next,new(staleReturnPreview.RowVersion,
            staleReturnPreview.AssignmentId,staleReturnPreview.Plan.Basis,returnStart.AddHours(3),Guid.NewGuid(),staleReturnPreview.PreviewBasis),seed.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>Cmd("depot-return-confirm"));
        Assert.Equal(2,await db.AuditLogs.CountAsync(a=>a.EntityId==trip&&(a.Action=="EXECUTION_DEPOT_RETURN_START"||a.Action=="EXECUTION_DEPOT_RETURN_CONFIRM")));
        using var factory=new TripExecutionApiFactory(planningRoutes:true);
        using var http=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        http.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(seed.DriverAccount));
        using var replayHttp=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-start",startCommand);
        Assert.Equal(System.Net.HttpStatusCode.OK,replayHttp.StatusCode);
        using var repeatedHttp=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-confirm",new ExecutionCommand(p.RowVersion,Guid.NewGuid()));
        Assert.Equal(System.Net.HttpStatusCode.Conflict,repeatedHttp.StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(b.DriverAccount));
        using var wrongOwner=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-confirm",new ExecutionCommand(p.RowVersion,Guid.NewGuid()));
        Assert.Equal(System.Net.HttpStatusCode.NotFound,wrongOwner.StatusCode);
        // Moving an unstarted assignment across another trip must reconnect both sides,
        // preserve the other trip's times and never leave a B -> C -> B source cycle.
        var futureClock=new DepotClock(day.AddHours(1));
        var futurePlanning=new TripPlanningService(db,routes,futureClock,TestDepot);
        var move=await futurePlanning.PreviewAssignedAsync(next,day.AddHours(2),seed.Admin,default);
        await futurePlanning.ReplanAssignedAsync(next,Replan(move,day.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        var thirdSeed=await TripExecutionSeed.CreateAsync(c);
        var thirdStart=day.AddHours(5);
        var third=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{thirdSeed.Code}-t',{thirdSeed.Request},'{thirdStart:O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {third},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={thirdSeed.Request}");
        var thirdPlan=await futurePlanning.PreviewTripAsync(third,default);var thirdTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third);
        await futurePlanning.ApplyAsync(third,new(thirdTrip.RowVersion,thirdPlan.Basis,thirdStart),seed.Admin,default);db.ChangeTracker.Clear();
        thirdTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third);
        await new DirectAssignmentService(db,futureClock,futurePlanning).AssignAsync(third,driver,seed.Admin,thirdTrip.RowVersion,thirdTrip.PlanningBasis!,default);db.ChangeTracker.Clear();
        Assert.Equal(next,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==third)).ConnectionSourceTripId);
        var crossed=await futurePlanning.PreviewAssignedAsync(next,day.AddHours(7),seed.Admin,default);
        Assert.Equal("Eligible",crossed.Driver.Outcome);
        Assert.Contains(crossed.Driver.ChainUpdates!,u=>u.TripId==third&&u.SourceTripId==trip);
        await futurePlanning.ReplanAssignedAsync(next,Replan(crossed,day.AddHours(7)),seed.Admin,default);db.ChangeTracker.Clear();
        Assert.Equal(third,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==next)).ConnectionSourceTripId);
        Assert.Equal(trip,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==third)).ConnectionSourceTripId);
        Assert.Equal(thirdStart,(await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third)).ExecutionStartAt);
        output.WriteLine("Upgrade preserved 60min; new policy 30min; 06:30 rejected/07:00 allowed; ended assignment return, replay/stale/order/role guards; ETA never becomes actual.");
        AssignedReplanInput Replan(AssignedReplanPreview x,DateTimeOffset start)=>new(x.RowVersion,x.AssignmentId,x.Plan.Basis,start,Guid.NewGuid(),x.PreviewBasis);
        async Task<ExecutionProgress> Cmd(string action,long? stop=null)=>await service.CommandAsync(seed.DriverAccount,trip,action,stop,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        async Task Apply(string sql){await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
    }
    private sealed class DepotClock(DateTimeOffset now):TimeProvider {
        private DateTimeOffset current=now;
        public DateTimeOffset Now { get=>current;set=>current=new(value.UtcTicks-value.UtcTicks%10,TimeSpan.Zero); }
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class DepotRoutes:IRoutingService
    {
        public double DepotSeconds=3600;
        public Func<Task>? BeforeNextRoute;
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)
        {
            var hook=BeforeNextRoute;BeforeNextRoute=null;if(hook is not null)await hook();
            var seconds=points[0].Latitude==10.9 ? 1800d : points[^1].Latitude==10.9 ? 2400d : 600d;
            // First trip example specifically needs one hour from depot; subsequent request uses 30min below.
            if(points[0].Latitude==10.9 && points[^1].Latitude==10)seconds=DepotSeconds;
            return new RouteCalculationResult(1000,seconds,points){Legs=[new RouteLegResult(1000,seconds)]};
        }
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    private static Task<ReturnSourceFixture> PrecisionFixtureAsync()=>ReturnSourceFixture.CreateAsync(precisionDatabase:true);
    private sealed class PrecisionRoute(double seconds,bool malformed=false):IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)=>
            Task.FromResult(new RouteCalculationResult(1000,seconds,points){Legs=malformed?[]:[new(1000,seconds)]});
    }
    private static TripExecutionService PrecisionService(ReturnSourceFixture f,double seconds,bool malformed=false)=>new(f.Db,f.Clock,TestDepot,
        new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),new PrecisionRoute(seconds,malformed));

    [Log31Fact]
    public async Task DepotReturnFractionalDurationSurvivesPostgreSqlRoundTrip()
    {
        await using var f=await PrecisionFixtureAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var ready=await f.CompleteAsync(trip);f.Clock.Now=f.Clock.Now.AddTicks(7);
        const double seconds=1.0000006;
        var ticks=f.Clock.Now.UtcTicks;var started=new DateTimeOffset(ticks-ticks%10,TimeSpan.Zero);
        await using(var probe=new NpgsqlCommand("SELECT @started::timestamptz, @estimate::timestamptz, @started::timestamptz+make_interval(secs=>@seconds::double precision), @started::timestamptz>=work_completed_at, @seconds::double precision>=0 AND @seconds::double precision<'Infinity'::double precision, EXISTS(SELECT 1 FROM drivers WHERE driver_id=@driver), @estimate::timestamptz=@started::timestamptz+make_interval(secs=>@seconds::double precision) FROM trips WHERE trip_id=@trip",f.Connection))
        {
            probe.Parameters.AddWithValue("started",started);probe.Parameters.AddWithValue("estimate",started.AddSeconds(seconds));probe.Parameters.AddWithValue("seconds",seconds);probe.Parameters.AddWithValue("driver",f.Driver);probe.Parameters.AddWithValue("trip",trip);
            await using var reader=await probe.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());
            output.WriteLine($"Npgsql round-trip: start={reader.GetDateTime(0):O}; legacy ETA={reader.GetDateTime(1):O}; PostgreSQL ETA={reader.GetDateTime(2):O}; work-order={reader.GetBoolean(3)}, finite-duration={reader.GetBoolean(4)}, driver-exists={reader.GetBoolean(5)}, legacy-ETA-equal={reader.GetBoolean(6)}; depot=verified synthetic 10.9/106.7 with nonempty basis.");
            Assert.True(reader.GetBoolean(3));Assert.True(reader.GetBoolean(4));Assert.True(reader.GetBoolean(5));Assert.False(reader.GetBoolean(6));
        }
        var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
        try{await PrecisionService(f,seconds).CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);}
        catch(DbUpdateException e)
        {
            output.WriteLine($"Save rejected: {(e.InnerException as PostgresException)?.SqlState}/{(e.InnerException as PostgresException)?.ConstraintName}");
            f.Db.ChangeTracker.Clear();Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).DepotReturnStartedAt);
            Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));throw;
        }
        await AssertSavedPrecision(f,trip,seconds);
    }
    [Log31Fact]
    public async Task DepotReturnIntegerFractionalAndMicrosecondBoundariesStartConfirmAndReplay()
    {
        foreach(var seconds in new[]{0d,1d,3600d,0.00000049,0.0000005,0.00000051,0.0000009,1.0000004,1.0000005,1.0000006,3600.1234567})
        {
            await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
            var ready=await DeliverAllAsync(f,trip);Assert.NotNull(ready.WorkCompletedAt);Assert.Null(ready.Handover);Assert.True(ready.DepotReturn!.CanStart);
            f.Clock.Now=f.Clock.Now.AddTicks(7);
            var service=PrecisionService(f,seconds);var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
            var started=await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);
            var replay=await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);Assert.Equal(started.RowVersion,replay.RowVersion);
            await AssertSavedPrecision(f,trip,seconds);
            f.Clock.Now=started.DepotReturn!.EstimatedAt!.Value.AddMinutes(1);
            var confirm=new ExecutionCommand(started.RowVersion,Guid.NewGuid());
            var returned=await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,confirm,default);
            var confirmedReplay=await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,confirm,default);
            Assert.Equal(returned.RowVersion,confirmedReplay.RowVersion);Assert.NotNull(returned.DepotReturn!.ReturnedAt);await AssertSavedPrecision(f,trip,seconds);
            Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
            Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_CONFIRM"));
            Assert.Equal(1,await f.Db.IdempotencyRequests.CountAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            output.WriteLine($"duration={seconds:R}: delivered -> started -> Npgsql round-trip -> returned; command replay unchanged; one start/confirm audit each.");
        }
    }
    private static async Task<ExecutionProgress> DeliverAllAsync(ReturnSourceFixture f,long trip)
    {
        var p=await f.CommandAsync(trip,"start");
        foreach(var stop in p.Stops)
        {
            f.Clock.Now+=TimeSpan.FromMinutes(1);p=await f.CommandAsync(trip,"arrive",stop.Id);
            f.Clock.Now+=TimeSpan.FromMinutes(1);p=await f.CommandAsync(trip,"service",stop.Id);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop.Id},'fixture.png','image/png',1,repeat('a',64),'precision-{Guid.NewGuid():N}',{f.DriverAccount})");
            f.Clock.Now+=TimeSpan.FromMinutes(1);var lot=stop.Cargo.Single();
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot.Id,lot.ExpectedQuantity,lot.ExpectedWeightKg,null)]),default);
        }
        return p;
    }
    [Log31Fact]
    public async Task DepotReturnInvalidDurationsOrProviderShapeNeverWritePartialState()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var ready=await DeliverAllAsync(f,trip);
        foreach(var (seconds,malformed) in new[]{(-1d,false),(double.NaN,false),(double.PositiveInfinity,false),(double.NegativeInfinity,false),(double.MaxValue,false),(1d,true)})
        {
            var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());var service=PrecisionService(f,seconds,malformed);
            var error=await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default));
            Assert.Contains("tuyến",error.Message);await AssertNotWritten(f,trip,ready.RowVersion,command.CommandId);
        }
    }
    [Log31Fact]
    public async Task DepotReturnRightsVersionsClockAndMissingDepotOrRouteRemainGuarded()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var assigned=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>PrecisionService(f,1).CommandAsync(f.DriverAccount,trip,"depot-return-start",null,new ExecutionCommand(assigned.RowVersion,Guid.NewGuid()),default));
        var ready=await DeliverAllAsync(f,trip);var service=PrecisionService(f,1);
        var checks=new List<(long Actor,TripExecutionService Service,ExecutionCommand Command,Type Error)>
        {
            (f.DriverAccount,service,new(ready.RowVersion-1,Guid.NewGuid()),typeof(ConflictException)),
            (f.Admin,service,new(ready.RowVersion,Guid.NewGuid()),typeof(ForbiddenException)),
            (f.DriverAccount,new(f.Db,f.Clock,Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions()),new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),new PrecisionRoute(1)),new(ready.RowVersion,Guid.NewGuid()),typeof(ConflictException)),
            (f.DriverAccount,new(f.Db,f.Clock,TestDepot,new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector())),new(ready.RowVersion,Guid.NewGuid()),typeof(ConflictException))
        };
        var other=await TripExecutionSeed.CreateAsync(f.Connection);checks.Add((other.DriverAccount,service,new(ready.RowVersion,Guid.NewGuid()),typeof(NotFoundException)));
        foreach(var test in checks)
        {
            var error=await Record.ExceptionAsync(()=>test.Service.CommandAsync(test.Actor,trip,"depot-return-start",null,test.Command,default));Assert.NotNull(error);Assert.Equal(test.Error,error.GetType());await AssertNotWritten(f,trip,ready.RowVersion,test.Command.CommandId);
        }
        f.Clock.Now=ready.WorkCompletedAt!.Value.AddTicks(-10);var early=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,early,default));await AssertNotWritten(f,trip,ready.RowVersion,early.CommandId);
    }
    [Log31Fact]
    public async Task DepotReturnUnexpectedDatabaseFailureRollsBackTripAuditAndIdempotency()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var ready=await DeliverAllAsync(f,trip);
        await f.Sql("CREATE FUNCTION fixture_reject_return_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='EXECUTION_DEPOT_RETURN_START' THEN RAISE EXCEPTION USING ERRCODE='23514',CONSTRAINT='fixture_depot_audit_failure',MESSAGE='Synthetic audit failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER fixture_reject_return_audit BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION fixture_reject_return_audit();");
        var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());var service=PrecisionService(f,1.0000006);
        var error=await Assert.ThrowsAsync<DbUpdateException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default));
        Assert.Equal("fixture_depot_audit_failure",Assert.IsType<PostgresException>(error.InnerException).ConstraintName);await AssertNotWritten(f,trip,ready.RowVersion,command.CommandId);
        await f.Sql("DROP TRIGGER fixture_reject_return_audit ON audit_logs; DROP FUNCTION fixture_reject_return_audit();");
        await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);await AssertSavedPrecision(f,trip,1.0000006);
    }
    private static async Task AssertNotWritten(ReturnSourceFixture f,long trip,long version,Guid command)
    {
        f.Db.ChangeTracker.Clear();var row=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);Assert.Null(row.DepotReturnStartedAt);Assert.Null(row.DepotReturnEstimatedAt);Assert.Null(row.DepotReturnDriverId);Assert.Equal(version,row.RowVersion);
        Assert.Null(row.DepotReturnedAt);Assert.Null(row.DepotReturnRouteSeconds);Assert.Null(row.DepotLatitude);Assert.Null(row.DepotLongitude);Assert.Null(row.DepotLocationSource);
        Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.ToString("N")));Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
    }
    [Log31Fact]
    public async Task DepotReturnPrecisionRetainsDirectAndViaDepotChainGuards()
    {
        foreach(var viaDepot in new[]{false,true})
        {
            await using var f=await PrecisionFixtureAsync();var a=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);await DeliverAllAsync(f,a);
            var bStart=f.Clock.Now.AddMinutes(viaDepot?180:20);var b=await f.AssignAsync(bStart);
            Assert.Equal(viaDepot?"ViaDepot":"Direct",(await f.Db.TripAssignments.AsNoTracking().SingleAsync(x=>x.TripId==b)).ConnectionMode);
            var service=PrecisionService(f,1.0000006);var current=await service.ReadAsync(f.DriverAccount,a,default);
            if(viaDepot)
            {
                var started=await service.CommandAsync(f.DriverAccount,a,"depot-return-start",null,new ExecutionCommand(current.RowVersion,Guid.NewGuid()),default);
                f.Clock.Now=bStart;await Assert.ThrowsAsync<ConflictException>(()=>f.CommandAsync(b,"start"));
                await service.CommandAsync(f.DriverAccount,a,"depot-return-confirm",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
            }
            else await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,a,"depot-return-start",null,new ExecutionCommand(current.RowVersion,Guid.NewGuid()),default));
            f.Clock.Now=bStart;await DeliverAllAsync(f,b);
            var old=await service.ReadAsync(f.DriverAccount,a,default);Assert.False(old.DepotReturn!.CanStart);Assert.False(old.DepotReturn.CanConfirm);
            var latest=await service.ReadAsync(f.DriverAccount,b,default);Assert.True(latest.DepotReturn!.CanStart);
            await service.CommandAsync(f.DriverAccount,b,"depot-return-start",null,new ExecutionCommand(latest.RowVersion,Guid.NewGuid()),default);await AssertSavedPrecision(f,b,1.0000006);
        }
    }
    private static async Task AssertSavedPrecision(ReturnSourceFixture f,long trip,double seconds)
    {
        f.Db.ChangeTracker.Clear();var saved=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(seconds,saved.DepotReturnRouteSeconds);Assert.NotNull(saved.DepotReturnStartedAt);Assert.Equal(f.Driver,saved.DepotReturnDriverId);
        await using var check=new NpgsqlCommand("SELECT depot_return_started_at>=work_completed_at, depot_return_estimated_at=depot_return_started_at+make_interval(secs=>depot_return_route_seconds), depot_return_route_seconds>=0 AND depot_return_route_seconds<'Infinity'::double precision, depot_latitude BETWEEN -90 AND 90 AND depot_longitude BETWEEN -180 AND 180 AND NOT(depot_latitude=0 AND depot_longitude=0), length(btrim(depot_location_source))>0, depot_returned_at IS NULL OR depot_returned_at>=depot_return_started_at FROM trips WHERE trip_id=@trip",f.Connection);
        check.Parameters.AddWithValue("trip",trip);await using var row=await check.ExecuteReaderAsync();Assert.True(await row.ReadAsync());for(var i=0;i<6;i++)Assert.True(row.GetBoolean(i),$"Constraint component {i} failed after Npgsql round-trip.");
    }
}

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
            var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Cargo fixture',1000,100) RETURNING vehicle_type_id");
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
                    new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,2,0,"two held bags")]),default);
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
