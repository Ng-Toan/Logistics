extern alias DriverWeb;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Realtime;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using Npgsql;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private sealed class SimulationSwitch : IOptionsMonitor<GpsSimulationOptions>
    {
        public GpsSimulationOptions CurrentValue { get; set; } = new() { Enabled = true };
        public GpsSimulationOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<GpsSimulationOptions, string?> listener) => null;
    }
    private static TripExecutionService SimService(ReturnSourceFixture f, SimulationSwitch flag) => new(f.Db, f.Clock, TestDepot,
        new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()), f.Routes, flag);
    private sealed class SimulationEvidence : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "log32-evidence-" + Guid.NewGuid().ToString("N"));
        public SimulationEvidence() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(Path.GetFileName(full), "^log32-evidence-[a-f0-9]{32}$")) throw new InvalidOperationException("Unsafe test evidence cleanup.");
            Directory.Delete(full, true);
        }
    }

    [Log31Fact]
    public async Task Log32SimulationFlagSourceAndChangedBasisAreEnforcedByPostgreSqlWritePath()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var trip = await f.AssignAsync(f.Day.AddHours(2));
        var flag = new SimulationSwitch(); var execution = SimService(f, flag);
        Assert.False((await execution.ReadGpsJourneyAsync(f.DriverAccount, trip, default)).CanSend);
        f.Clock.Now = f.Day.AddHours(2); await f.CommandAsync(trip, "start");
        var journey = await execution.ReadGpsJourneyAsync(f.DriverAccount, trip, default);
        Assert.True(journey.Enabled); Assert.True(journey.CanSend); Assert.True(journey.Segment is not null, journey.BlockedReason);
        Assert.Equal("AssignmentConnection/AdditionalRouting", journey.Segment.RouteBasis);
        Assert.False(string.IsNullOrEmpty(journey.Segment.RouteFingerprint));
        Assert.Equal(3600, journey.Segment.DurationSeconds); // Routing to first pickup, never total trip/handling/buffer.
        var gps = new RealtimeTripService(f.Db, f.Clock, flag, TestDepot);
        var sample = new DriverLocationRequest(trip, 10m, 106m, 10, true, f.Clock.Now, Guid.NewGuid(), journey.Basis);
        flag.CurrentValue = new() { Enabled = false };
        Assert.False((await execution.ReadGpsJourneyAsync(f.DriverAccount, trip, default)).Enabled);
        await Assert.ThrowsAsync<ForbiddenException>(() => gps.RecordLocationAsync(f.DriverAccount, sample, default));
        Assert.False(await f.Db.GpsLocations.AnyAsync());
        // Real GPS remains usable with the feature disabled.
        Assert.False((await gps.RecordLocationAsync(f.DriverAccount, sample with { IsSimulated = false }, default)).IsSimulated);
        flag.CurrentValue = new() { Enabled = true }; f.Clock.Now += TimeSpan.FromSeconds(30);
        sample = sample with { CapturedAt = f.Clock.Now, SampleId = Guid.NewGuid() };
        var recorded = await gps.RecordLocationAsync(f.DriverAccount, sample, default);
        Assert.True(recorded.IsSimulated);
        Assert.Equal(GpsSource.Simulated, (await f.Db.GpsLocations.AsNoTracking().SingleAsync(g => g.Id == recorded.LocationId)).Source);
        Assert.True(await f.Db.GpsRealtimeOutbox.AnyAsync(o => o.GpsLocationId == recorded.LocationId));
        Assert.All((await f.Service.ReadAsync(f.DriverAccount, trip, default)).Stops, s => Assert.Null(s.ArrivedAt));
        await Assert.ThrowsAsync<ConflictException>(() => gps.RecordLocationAsync(f.DriverAccount, sample, default));
        f.Clock.Now += TimeSpan.FromSeconds(30);
        await f.CommandAsync(trip, "arrive", (await f.Service.ReadAsync(f.DriverAccount, trip, default)).Stops[0].Id);
        await Assert.ThrowsAsync<ForbiddenException>(() => gps.RecordLocationAsync(f.DriverAccount, sample with { CapturedAt = f.Clock.Now, SampleId = Guid.NewGuid() }, default));
        var changed = await execution.ReadGpsJourneyAsync(f.DriverAccount, trip, default);
        Assert.NotEqual(journey.Basis, changed.Basis); Assert.True(changed.Segment!.AtDestination);
        await Assert.ThrowsAsync<ForbiddenException>(() => gps.RecordLocationAsync(f.Admin, sample, default));
        // A provider response from an obsolete row version cannot create a runnable segment.
        f.Routes.BeforeRoute = async () => { await f.CommandAsync(trip, "service", (await f.Service.ReadAsync(f.DriverAccount, trip, default)).Stops[0].Id); };
        await Assert.ThrowsAsync<ConflictException>(() => execution.ReadGpsJourneyAsync(f.DriverAccount, trip, default));
    }

    [Log31Fact]
    public async Task Log32SavedReturnGpsHasBoundedOwnershipAndDoesNotReopenFinishedWork()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var a = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2);
        await f.CompleteAsync(a, finish: false);
        var flag = new SimulationSwitch(); var service = SimService(f, flag);
        var empty = await service.ReadGpsJourneyAsync(f.DriverAccount, a, default);
        Assert.Null(empty.Segment); Assert.Contains("Không còn hàng", empty.BlockedReason!);
        await f.CommandAsync(a, "finish");
        var b = await f.AssignAsync(f.Clock.Now.AddHours(3));
        Assert.Equal("ViaDepot", (await f.Db.TripAssignments.AsNoTracking().SingleAsync(x => x.TripId == b)).ConnectionMode);
        var pair = (A: a, B: b);
        var completed = await f.Service.ReadAsync(f.DriverAccount, pair.A, default);
        Assert.False((await service.ReadGpsJourneyAsync(f.DriverAccount, pair.A, default)).CanSend);
        await f.CommandAsync(pair.A, "depot-return-start");
        var journey = await service.ReadGpsJourneyAsync(f.DriverAccount, pair.A, default);
        Assert.True(journey.CanSend); Assert.Equal("DepotReturn", journey.Segment!.Kind);
        var gps = new RealtimeTripService(f.Db, f.Clock, flag, TestDepot);
        var sample = new DriverLocationRequest(pair.A, 10m, 106m, 10, true, f.Clock.Now, Guid.NewGuid(), journey.Basis);
        Assert.True((await gps.RecordLocationAsync(f.DriverAccount, sample, default)).IsSimulated);
        var read = await f.Service.ReadAsync(f.DriverAccount, pair.A, default);
        Assert.Equal(completed.WorkCompletedAt, read.WorkCompletedAt); Assert.False(read.CanWrite);
        Assert.False(await f.Db.TripAssignments.AnyAsync(a => a.TripId == pair.A && a.IsCurrent));
        await Assert.ThrowsAsync<ConflictException>(() => f.CommandAsync(pair.B, "start"));
        await f.CommandAsync(pair.A, "depot-return-confirm"); f.Clock.Now += TimeSpan.FromSeconds(30);
        await Assert.ThrowsAsync<ForbiddenException>(() => gps.RecordLocationAsync(f.DriverAccount, sample with { CapturedAt = f.Clock.Now, SampleId = Guid.NewGuid() }, default));
        Assert.False((await service.ReadGpsJourneyAsync(f.DriverAccount, pair.A, default)).CanSend);
        f.Clock.Now += TimeSpan.FromHours(3); await f.CompleteAsync(pair.B);
        Assert.False((await service.ReadGpsJourneyAsync(f.DriverAccount, pair.A, default)).CanSend);
        Assert.False((await f.Service.ReadAsync(f.DriverAccount, pair.A, default)).DepotReturn!.CanStart);
    }

    [Log31Fact]
    public async Task Log32FinalDeliveryAtomicallyCompletesWorkReplaysAndExposesOnlyOwnedSuccessor()
    {
        await using var f = await ReturnSourceFixture.CreateAsync(futurePlans: true);
        // Both plans are genuinely future at assignment time (the SQL overdue guard
        // uses the database clock). Actual execution remains current/past evidence.
        var actualStart = DateTimeOffset.UtcNow.AddHours(-1);
        f.Clock.Now = actualStart.AddMinutes(-10);
        var a = await f.AssignAsync(f.Day.AddHours(2));
        var b = await f.AssignAsync(f.Day.AddHours(3.5));
        f.Clock.Now = actualStart;
        using var evidence = new SimulationEvidence();
        var service = new TripExecutionService(f.Db, f.Clock, TestDepot,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions { RootPath = evidence.Root }), new ContractEvidenceInspector()), f.Routes);
        var p = await f.CommandAsync(a, "start");
        StopResultInput? final = null;
        foreach (var stop in p.Stops)
        {
            f.Clock.Now += TimeSpan.FromMinutes(1); p = await f.CommandAsync(a, "arrive", stop.Id);
            f.Clock.Now += TimeSpan.FromMinutes(1); p = await f.CommandAsync(a, "service", stop.Id);
            await service.UploadAsync(f.DriverAccount, a, stop.Id, "synthetic.png", "image/png", SmallImage(1), default);
            f.Clock.Now += TimeSpan.FromMinutes(1);
            final = new(p.RowVersion, Guid.NewGuid(), [new(stop.Cargo[0].Id, 100, 100, null)]);
            p = await service.CommandAsync(f.DriverAccount, a, "result", stop.Id, final, default);
            if (stop.Kind == "Pickup") Assert.Null(p.WorkCompletedAt);
        }
        Assert.NotNull(p.WorkCompletedAt); Assert.Equal(p.Stops.Last().CompletedAt, p.WorkCompletedAt);
        Assert.Equal("AwaitingReconciliation", p.Status); Assert.False(p.CanWrite); Assert.Null(p.Handover);
        Assert.Equal(b, p.NextConnection!.TripId); Assert.True(p.NextConnection.AssignmentId > 0); Assert.NotNull(p.NextConnection.PickupAddress);
        var replay = await f.Service.CommandAsync(f.DriverAccount, a, "result", p.Stops.Last().Id, final!, default);
        Assert.Equal(p.WorkCompletedAt, replay.WorkCompletedAt); Assert.Equal(p.RowVersion, replay.RowVersion);
        Assert.Equal(2, await f.Db.AuditLogs.CountAsync(x => x.EntityId == a && x.Action == "EXECUTION_RESULT"));
        Assert.False(await f.Db.TripAssignments.AnyAsync(x => x.TripId == a && x.IsCurrent));
        Assert.Null((await f.Db.TripAssignments.SingleAsync(x => x.TripId == b)).StartedAt);
        output.WriteLine("Final delivery committed completion + ended assignment in same command; replay does not duplicate audit or start successor.");
    }

    [Log31Fact]
    public async Task Log32RealHttpSimulationFlagAndSourceSurviveApiAndDatabase()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var trip = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2); await f.CommandAsync(trip, "start");
        using var factory = new TripExecutionApiFactory(planningRoutes: true);
        using var enabled = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.Configure<GpsSimulationOptions>(o => o.Enabled = true)));
        using var http = enabled.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.DriverAccount));
        var journey = (await http.GetFromJsonAsync<GpsJourney>($"/api/trip-execution/{trip}/gps-journey"))!;
        Assert.True(journey.Enabled); Assert.True(journey.Segment is not null, journey.BlockedReason);
        var sample = new DriverLocationRequest(trip, 10m, 106m, 10, true, DateTimeOffset.UtcNow, Guid.NewGuid(), journey.Basis);
        using var response = await http.PostAsJsonAsync("/api/realtime/location", sample);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<DriverLocationUpdated>())!;
        Assert.True(saved.IsSimulated); Assert.Equal(GpsSource.Simulated, (await f.Db.GpsLocations.AsNoTracking().SingleAsync(x => x.Id == saved.LocationId)).Source);
        using var disabledHttp = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        disabledHttp.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;
        Assert.False((await disabledHttp.GetFromJsonAsync<GpsJourney>($"/api/trip-execution/{trip}/gps-journey"))!.Enabled);
        Assert.Equal(HttpStatusCode.Forbidden, (await disabledHttp.PostAsJsonAsync("/api/realtime/location", sample with { SampleId = Guid.NewGuid() })).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(f.Admin));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/api/trip-execution/{trip}/gps-journey")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync("/api/realtime/location", sample)).StatusCode);
    }

    [Log31Fact]
    public async Task Log32GpsUpgradePreservesEvidenceAndSqlImmutabilityAndRejectsEndedReturn()
    {
        await using var f = await ReturnSourceFixture.CreateAsync(beforeSimulation: true);
        var trip = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2);
        var completed = await f.CompleteAsync(trip);
        await f.CommandAsync(trip, "depot-return-start");
        async Task Insert() => await f.Sql($"INSERT INTO gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at,sample_id) VALUES ({trip},{f.Driver},10,106,'SIMULATED',clock_timestamp(),clock_timestamp(),'{Guid.NewGuid()}')");
        Assert.Equal("P1130", (await Assert.ThrowsAsync<PostgresException>(Insert)).SqlState);
        var before = await f.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s => s.Name.Contains("LOG_32")));
        var after = await f.Db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip);
        Assert.Equal(before.RowVersion, after.RowVersion); Assert.Equal(completed.WorkCompletedAt, after.WorkCompletedAt);
        await Insert();
        Assert.Equal("P1131", (await Assert.ThrowsAsync<PostgresException>(() => f.Sql($"UPDATE gps_locations SET latitude=11 WHERE trip_id={trip}"))).SqlState);
        await f.CommandAsync(trip, "depot-return-confirm");
        Assert.Equal("P1130", (await Assert.ThrowsAsync<PostgresException>(Insert)).SqlState);
        output.WriteLine("Forward upgrade allows only saved unfinished return, preserves work/assignment data, immutable GPS remains protected, confirmed return rejects new SQL GPS.");
    }

    private sealed class SimulationBridge(HttpMessageHandler api, long actor, string token) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker backend = new(api, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object? body = request.RequestUri!.AbsolutePath switch
            {
                "/api/auth/driver/login" => new Logistics.Contracts.Authentication.LoginResponse(actor, "simulation.fixture", "Driver", token,
                    DateTimeOffset.UtcNow.AddMinutes(10), "synthetic-refresh", DateTimeOffset.UtcNow.AddDays(1), false),
                "/api/auth/me" => new Logistics.Contracts.Authentication.CurrentUserResponse(actor, "simulation.fixture", "Driver", false),
                _ => null
            };
            return body is null ? backend.SendAsync(request, ct)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }

    [Log31Fact]
    public async Task Log32DriverCookieCsrfProxyToRealApiPreservesSimulationThroughPostgreSqlAndSnapshot()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        var trip = await f.AssignAsync(f.Day.AddHours(2)); f.Clock.Now = f.Day.AddHours(2); await f.CommandAsync(trip, "start");
        using var api = new TripExecutionApiFactory(planningRoutes: true);
        using var enabledApi = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.Configure<GpsSimulationOptions>(o => o.Enabled = true)));
        using var initialize = enabledApi.CreateClient();
        using var bridge = new SimulationBridge(enabledApi.Server.CreateHandler(), f.DriverAccount, await api.TokenAsync(f.DriverAccount));
        using var web = new WebApplicationFactory<DriverWeb::Logistics.Driver.Web.DriverWebMarker>().WithWebHostBuilder(b =>
            b.UseEnvironment("Testing").UseStaticWebAssets().UseSetting("ReloadStaticAssetsAtRuntime", "false")
            .ConfigureAppConfiguration((_, c) => { c.Sources.Clear(); c.AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = "https://localhost:7202/" }); })
            .ConfigureTestServices(s => {
                s.RemoveAll<DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient>();
                s.AddTransient(_ => new DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient(new HttpClient(bridge) { BaseAddress = new("https://localhost:7202/") }));
                s.RemoveAll<DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient>();
                s.AddTransient(_ => new DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient(new HttpClient(bridge) { BaseAddress = new("https://localhost:7202/") }));
                s.AddHttpClient("DriverGps").ConfigurePrimaryHttpMessageHandler(() => bridge);
            }));
        using var http = web.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
        Assert.Equal(HttpStatusCode.Redirect, (await http.GetAsync($"/driver-data/execution/{trip}/gps-journey")).StatusCode);
        static string Csrf(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var login = await http.GetStringAsync("/account/login");
        using var signedIn = await http.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["Username"] = "simulation.fixture", ["Password"] = "synthetic-login-only", ["__RequestVerificationToken"] = Csrf(login) }));
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        var page = await http.GetStringAsync("/Home/Overview");
        Assert.Contains("executionGpsPanel", page); Assert.Contains("nextWorkDialog", page);
        Assert.DoesNotContain("synthetic-refresh", page); Assert.DoesNotContain(await api.TokenAsync(f.DriverAccount), page);
        var journey = (await http.GetFromJsonAsync<GpsJourney>($"/driver-data/execution/{trip}/gps-journey"))!;
        Assert.True(journey.Enabled); Assert.NotNull(journey.Segment);
        var sample = new { tripId = trip, latitude = 10m, longitude = 106m, accuracyMeters = 10, isSimulated = true,
            capturedAt = DateTimeOffset.UtcNow, sampleId = Guid.NewGuid(), journeyBasis = journey.Basis };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/driver-data/gps/location", sample)).StatusCode);
        Assert.False(await f.Db.GpsLocations.AnyAsync());
        using var command = new HttpRequestMessage(HttpMethod.Post, "/driver-data/gps/location") { Content = JsonContent.Create(sample) };
        command.Headers.Add("RequestVerificationToken", Csrf(page));
        using var response = await http.SendAsync(command); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(result.RootElement.GetProperty("isSimulated").GetBoolean());
        var saved = await f.Db.GpsLocations.AsNoTracking().SingleAsync(); Assert.Equal(GpsSource.Simulated, saved.Source);
        Assert.True(await f.Db.GpsRealtimeOutbox.AnyAsync(x => x.GpsLocationId == saved.Id));
        initialize.DefaultRequestHeaders.Authorization = new("Bearer", await api.TokenAsync(f.Admin));
        var snapshot = (await initialize.GetFromJsonAsync<TripRealtimeSnapshot>($"/api/realtime/trips/{trip}/snapshot"))!;
        Assert.True(snapshot.LastLocation!.IsSimulated);
        output.WriteLine("Real Driver cookie + CSRF + proxy HTTP -> real API/JWT -> PostgreSQL GPS/outbox/snapshot. Login and road geometry are synthetic fixtures; no live credential/provider.");
    }
}
