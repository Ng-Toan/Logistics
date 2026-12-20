using Logistics.Api.Controllers;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Security.Claims;

namespace Logistics.IntegrationTests.Trips;

public sealed class DirectAssignmentHttpTests
{
    [Fact]
    public async Task AdminAssignsDirectlyUsingAuthenticatedActorAndNoConsentPayload()
    {
        using var basis = new GeoApiTests.GeoFactory();
        var service = new AssignmentStub();
        using var factory = basis.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDirectAssignmentService>(); services.AddSingleton<IDirectAssignmentService>(service);
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(basis.Admin, false).Token);
        using var result = await client.PostAsJsonAsync("/api/trips/21/assignments", new { driverId = 7, actorId = 9999, accepted = false, rowVersion = 3, planningBasis = "test-basis", chainBasis="test-chain" });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal((21L, 7L, basis.Admin.Id), service.LastCall);
        var body = await result.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("ASSIGNED", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("expiresAt", out _));
        Assert.False(body.TryGetProperty("offerId", out _));
    }

    private sealed class AssignmentStub : IDirectAssignmentService
    {
        public (long, long, long)? LastCall { get; private set; }
        public Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken)
        { LastCall = (tripId, driverId, actorId); return Task.FromResult(1L); }
        public Task<long> AssignAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, CancellationToken token)
        {
            Assert.Equal(3,rowVersion); Assert.Equal("test-basis",basis);
            return AssignAsync(tripId,driverId,actorId,token);
        }
    }
}

public sealed class PlanningHttpTests
{
    private static void Seed(GeoApiTests.GeoFactory factory, bool confirmed = true)
    {
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.TransportRequests.Add(new TransportRequest { Id=41, CustomerId=1, RequestCode="LOG30-preview", Status=TransportRequestStatus.Draft });
        db.RequestStops.AddRange(new RequestStop { Id=51,RequestId=41,StopType=StopType.Pickup,SequenceNumber=1,
                Address="Pickup",Latitude=10.77m,Longitude=106.69m,LocationConfirmedAt=confirmed ? DateTimeOffset.UtcNow : null,
                WindowStartAt=DateTimeOffset.MinValue,WindowEndAt=DateTimeOffset.MinValue },
            new RequestStop { Id=52,RequestId=41,StopType=StopType.Delivery,SequenceNumber=2,
                Address="Delivery",Latitude=10.78m,Longitude=106.70m,LocationConfirmedAt=DateTimeOffset.UtcNow });
        db.CargoLots.AddRange(new CargoLot { Id=61,RequestId=41,PickupStopId=51,DeliveryStopId=52,WeightKg=300,VolumeM3=1,Quantity=1 },
            new CargoLot { Id=62,RequestId=41,PickupStopId=51,DeliveryStopId=52,WeightKg=200,VolumeM3=1,Quantity=1 });
        db.SaveChanges();
    }

    [Fact]
    public async Task PreviewUsesPersistedLotsAndNeverReservesOrCreatesTrip()
    {
        using var factory=new GeoApiTests.GeoFactory(); using var client=factory.CreateClient(); Seed(factory);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        var start=DateTimeOffset.UtcNow.AddDays(30);
        using var response=await client.PostAsJsonAsync("/api/transport-requests/41/planning-preview",new { startAt=start, travelSeconds=0, handlingSeconds=0, eligible=true });
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var result=(await response.Content.ReadFromJsonAsync<PlanningResult>())!;
        Assert.Equal("Calculated",result.Outcome); Assert.Equal(3600,result.HandlingSeconds);
        Assert.All(result.Stops,s=>Assert.Equal(500,s.WeightKg));
        Assert.Equal(start.AddSeconds(3660),result.CompletionAt);
        Assert.Equal(result.CompletionAt!.Value.AddMinutes(30),result.OccupiedUntil);Assert.Equal(2,result.PolicyVersion);
        using var scope=factory.Services.CreateScope(); var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        Assert.Empty(db.Trips); Assert.Empty(db.TripAssignments); Assert.Empty(db.AuditLogs);
    }

    [Theory][InlineData(false,false)][InlineData(true,true)]
    public async Task MissingCoordinatesOrProviderFailureRemainInsufficient(bool confirmed,bool failProvider)
    {
        using var factory=new GeoApiTests.GeoFactory(); using var client=factory.CreateClient(); Seed(factory,confirmed);
        if(failProvider)factory.Providers.Failure=Logistics.Application.Geospatial.GeoFailure.Timeout;
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        var result=await client.PostAsJsonAsync("/api/transport-requests/41/planning-preview",new PlanningInput(DateTimeOffset.UtcNow.AddDays(1)));
        var plan=(await result.Content.ReadFromJsonAsync<PlanningResult>())!;
        Assert.Equal("InsufficientData",plan.Outcome); Assert.Null(plan.TravelSeconds); Assert.Null(plan.CompletionAt);
    }

    [Fact]
    public async Task NoTimeAnchorReturnsOnlyDuration()
    {
        using var factory=new GeoApiTests.GeoFactory(); using var client=factory.CreateClient(); Seed(factory);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        var response=await client.PostAsJsonAsync("/api/transport-requests/41/planning-preview",new PlanningInput());
        var plan=(await response.Content.ReadFromJsonAsync<PlanningResult>())!;
        Assert.Equal("Calculated",plan.Outcome); Assert.Null(plan.StartAt);
        Assert.Contains(plan.Issues,i=>i.Code=="NoAnchor");
    }

    [Theory][InlineData(false,401)][InlineData(true,403)]
    public async Task PlanningRequiresAdmin(bool driver,int status)
    {
        using var factory=new GeoApiTests.GeoFactory(); using var client=factory.CreateClient();
        if(driver)client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Token(factory.Driver));
        var response=await client.PostAsJsonAsync("/api/transport-requests/41/planning-preview",new PlanningInput());
        Assert.Equal(status,(int)response.StatusCode); Assert.Equal(0,factory.Providers.Calls);
    }

    [Fact]
    public async Task LegacyAssignmentPayloadCannotBypassRequiredPlanVersion()
    {
        using var factory=new GeoApiTests.GeoFactory(); using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        var response=await client.PostAsJsonAsync("/api/trips/41/assignments",new { driverId=7 });
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
    }
}

public sealed class TripExecutionHttpTests
{
    [Theory][InlineData("Driver")][InlineData("Staff")]
    public async Task MonitoringApiNeverGrantsNonAdminListDetailOrEvidence(string role)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions{Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account{Id=82,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="monitor-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        foreach(var path in new[]{"/api/simulation-monitoring","/api/simulation-monitoring/capability","/api/simulation-monitoring/drivers/1","/api/simulation-monitoring/drivers/1/trips/1/evidence/1"})
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(path)).StatusCode);
    }
    [Theory]
    [InlineData("Admin")]
    [InlineData("Staff")]
    public async Task SimulationJourneyIsDriverOnlyEvenWhenCalledDirectly(string role)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions {Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account {Id=72,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="simulation-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/trip-execution/1/gps-journey")).StatusCode);
    }
    [Theory]
    [InlineData("Driver",false)]
    [InlineData("Staff",false)]
    [InlineData("Driver",true)]
    [InlineData("Staff",true)]
    public async Task AssignedReplanRoutesRejectNonAdminRoles(string role,bool save)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions {Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account {Id=62,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="replan-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        using var response=save
            ? await client.PutAsJsonAsync("/api/trips/1/assigned-plan",new {rowVersion=0,assignmentId=1,basis="fixture",startAt=DateTimeOffset.UtcNow.AddDays(1),commandId=Guid.NewGuid(),previewBasis="fixture"})
            : await client.PostAsJsonAsync("/api/trips/1/assigned-plan-preview",new {startAt=DateTimeOffset.UtcNow.AddDays(1)});
        Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
    }
    [Theory]
    [InlineData("start",false,401)]
    [InlineData("start",true,403)]
    [InlineData("confirm-handover",false,401)]
    public async Task WriteRoutesUseAuthenticationAndRolePolicy(string action,bool admin,int expected)
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        if(admin)client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Admin));
        using var response=await client.PostAsJsonAsync($"/api/trip-execution/1/{action}",new {rowVersion=0,commandId=Guid.NewGuid(),items=Array.Empty<object>()});
        Assert.Equal((HttpStatusCode)expected,response.StatusCode);
    }
    [Theory]
    [InlineData("/api/trip-execution/1/confirm-handover")]
    [InlineData("/api/trip-execution/1/stops/2/arrive")]
    [InlineData("/api/trip-execution/1/stops/2/service")]
    [InlineData("/api/trip-execution/1/stops/2/result")]
    public async Task DriverCannotConfirmWarehouseOrAccessAnotherDriversTrip(string path)
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Driver));
        using var response=await client.PostAsJsonAsync(path,new {rowVersion=0,commandId=Guid.NewGuid(),items=Array.Empty<object>()});
        Assert.Equal(path.EndsWith("confirm-handover")?HttpStatusCode.Forbidden:HttpStatusCode.NotFound,response.StatusCode);
    }
    [Fact]
    public async Task ReadAndFileOwnershipAreEnforcedByServiceNotOnlyButtons()
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        using(var scope=f.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Customers.Add(new Customer{Id=31,CustomerName="Execution fixture"});
            db.TransportRequests.Add(new TransportRequest{Id=31,CustomerId=31,RequestCode="L31-REQ"});
            db.Trips.Add(new Trip{Id=31,RequestId=31,TripCode="L31-TRIP"});db.SaveChanges();
        }
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Driver));
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31/evidence/1")).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Admin));
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/trip-execution/31")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31/evidence/1")).StatusCode);
    }
}

public sealed class TripsControllerTests
{
    [Fact]
    public async Task CreateUsesAuthenticatedAdminAndReturnsDetailLocation()
    {
        var service = new RecordingService();
        var controller = new TripsController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "17")], "test"))
                }
            }
        };
        var start = DateTimeOffset.UtcNow.AddDays(1);
        var input = new CreateTripRequest(42, start, start.AddHours(2));

        var result = await controller.Create(input, CancellationToken.None);

        Assert.Equal(17, service.ActorId);
        Assert.Equal(input, service.Input);
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal(nameof(TripsController.Get), created.ActionName);
        Assert.Equal(7L, created.RouteValues!["id"]);
    }

    private sealed class RecordingService : ITripManagementService
    {
        public long ActorId { get; private set; }
        public CreateTripRequest? Input { get; private set; }
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, long actorId, CancellationToken token)
        {
            ActorId = actorId;
            Input = input;
            return Task.FromResult(new TripDetailResponse(
                new TripSummaryResponse(7, "TRP-7", input.RequestId, "REQ-42", "Test",
                    "WaitingAssignment", input.PlannedStartAt, input.PlannedEndAt, 0, 1, 1),
                null, null, [], [], true));
        }
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripDetailResponse> CancelFrameworkAsync(long id, CancelFrameworkTripRequest input,
            long actorId, CancellationToken token) => throw new NotImplementedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input,
            long actorId, CancellationToken token) => throw new NotImplementedException();
    }
}
