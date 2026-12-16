using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;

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
        public readonly Logistics.IntegrationTests.Support.LegacyFulfillmentCommands LegacyProgress=new();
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
            var vehicle = await f.Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Return source fixture',2500,100) RETURNING vehicle_type_id");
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
