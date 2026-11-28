using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.IntegrationTests.Geospatial;
using Logistics.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Trips;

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
