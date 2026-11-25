using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Trips;

public sealed class CompletedTripConnectionTests
{
    private static readonly DateTimeOffset Day=DateTimeOffset.Parse("2030-01-07T06:00:00+07:00");

    [Theory][InlineData(false)][InlineData(true)]
    public async Task MissingVolumeDoesNotMaskDefiniteFailureOrBecomeZero(bool onlyMissing)
    {
        using var f=new Fixture();var lot=f.Db.CargoLots.Local.Single(l=>l.RequestId==41);lot.VolumeM3=null;
        if(!onlyMissing)f.Db.Drivers.Local.Single(d=>d.Id==7).EmploymentStatus=DriverEmploymentStatus.OnLeave;
        await f.Db.SaveChangesAsync();var result=await f.Evaluate(180);
        Assert.Equal(onlyMissing ? "InsufficientData" : "Ineligible",result.Outcome);
        var volume=Assert.Single(result.Conditions!,c=>c.Code=="VolumeCapacity");Assert.Equal("InsufficientData",volume.Outcome);Assert.Null(Assert.Single(volume.Values).Actual);
        Assert.Contains(volume.Resources,r=>r.Kind=="CargoLot" && r.Id==lot.Id);Assert.DoesNotContain(result.Conditions!,c=>c.Code=="VolumeCapacity" && c.Outcome=="Failed");
        if(!onlyMissing)Assert.Contains(result.Conditions!,c=>c.Code=="Employment" && c.Outcome=="Failed");
    }

    [Fact]
    public async Task ExactWeightLimitPassesWhileVolumeFailsWithIndependentValues()
    {
        using var f=new Fixture();var lot=f.Db.CargoLots.Local.Single(l=>l.RequestId==41);lot.WeightKg=1500;lot.VolumeM3=12;
        var vehicle=f.Db.VehicleTypes.Local.Single(v=>v.Id==90);vehicle.MaximumWeightKg=1500;vehicle.MaximumVolumeM3=10;
        await f.Db.SaveChangesAsync();var result=await f.Evaluate(180);
        Assert.Equal("Ineligible",result.Outcome);
        var weight=Assert.Single(result.Conditions!,c=>c.Code=="WeightCapacity");Assert.Equal("Passed",weight.Outcome);Assert.Equal(new EvaluationValue("Khối lượng",1500,1500,"kg"),Assert.Single(weight.Values));
        var volume=Assert.Single(result.Conditions!,c=>c.Code=="VolumeCapacity");Assert.Equal("Failed",volume.Outcome);Assert.Contains("vượt 2 m³",volume.Message);
    }

    [Theory][InlineData("none","Failed")][InlineData("outside","Failed")][InlineData("buffer","Passed")]
    public async Task ShiftExplanationUsesExecutionAndOnlyPublishedOverlappingShifts(string scenario,string expected)
    {
        using var f=new Fixture();var shift=f.Db.WorkScheduleEntries.Local.Single();
        if(scenario=="none")f.Db.WorkSchedules.Local.Single().Status=WorkScheduleStatus.Draft;
        else shift.EndAt=Day.AddMinutes(scenario=="outside" ? 220 : 230); // start09:00, execution09:50, occupied10:50.
        await f.Db.SaveChangesAsync();var result=await f.Evaluate(180);
        var check=Assert.Single(result.Conditions!,c=>c.Code=="Shift");Assert.Equal(expected,check.Outcome);
        Assert.Equal(Day.AddMinutes(230),check.RequiredEndAt);
        if(scenario=="none")Assert.Null(check.ReferenceStartAt);
        if(scenario=="outside"){Assert.Equal(shift.EndAt,check.ReferenceEndAt);Assert.Contains("vượt cuối ca 10 phút",check.Message);}
        if(scenario=="buffer")Assert.Equal("Eligible",result.Outcome);
    }

    [Fact]
    public async Task MissingRelatedPlanIncludesCodeResourceAndDoesNotHideFailedVolume()
    {
        using var f=new Fixture();f.Prior.CompletedAt=null;f.Prior.Status=TripStatus.Assigned;
        f.Db.CargoLots.Local.Single(l=>l.RequestId==41).VolumeM3=101;await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(180);Assert.Equal("Ineligible",result.Outcome);
        var missing=Assert.Single(result.Conditions!,c=>c.Code=="OtherPlanMissing");Assert.Equal("InsufficientData",missing.Outcome);Assert.Contains("PRIOR-21",missing.Message);
        Assert.Contains("giờ hết chiếm lịch",missing.Message);Assert.Equal(21,Assert.Single(missing.Resources).Id);Assert.DoesNotContain(result.Issues,i=>i.Code=="Overlap");
    }

    [Fact]
    public async Task ConnectionCarriesShortfallAndActualBasisWithoutReleasingTravel()
    {
        using var f=new Fixture();var result=await f.Evaluate(130);var connection=Assert.Single(result.Connections);
        Assert.Equal("PRIOR-21",connection.TripCode);Assert.Equal("Failed",connection.Outcome);Assert.Equal(3000,connection.ShortfallSeconds);
        Assert.Equal(Day.AddMinutes(130),connection.ArrivalAt);Assert.Contains(result.Conditions!,c=>c.Code=="ConnectionTime" && c.Outcome=="Failed" && c.Message.Contains("thiếu 50 phút"));
    }

    [Fact]
    public async Task RelatedStalePlanHasResourceAndDoesNotClaimMissingRouteIsZero()
    {
        using var f=new Fixture();f.Prior.CompletedAt=null;f.Prior.Status=TripStatus.Assigned;await f.PreparePriorPlan();
        f.Db.TransportRequests.Local.Single(r=>r.Id==42).RowVersion++;await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(180);Assert.Equal("InsufficientData",result.Outcome);
        var stale=Assert.Single(result.Conditions!,c=>c.Code=="OtherPlanStale");Assert.Equal("PRIOR-21",Assert.Single(stale.Resources).Code);
        Assert.Contains("không khớp",stale.Message);Assert.Null(Assert.Single(result.Connections).TravelSeconds);
    }

    [Fact]
    public async Task NoRelatedWorkIsExplicitlyCheckedWithoutInventingZeroTravel()
    {
        using var f=new Fixture();f.Db.TripAssignments.Remove(f.Assignment);await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(180);Assert.Equal("Eligible",result.Outcome);Assert.Empty(result.Connections);
        Assert.Contains(result.Conditions!,c=>c.Code=="PreviousConnection" && c.Outcome=="Passed" && c.Message.Contains("Không có chuyến trước"));
        Assert.Contains(result.Conditions!,c=>c.Code=="NextConnection" && c.Outcome=="Passed");
    }

    [Fact]
    public async Task AmbiguousPreviousWorkListsEveryRelatedTripAndCannotConcludeTravel()
    {
        using var f=new Fixture();f.AddHistory(22,43,83,84,32,Day.AddHours(1),10.72m);await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(180);Assert.Equal("InsufficientData",result.Outcome);
        var check=Assert.Single(result.Conditions!,c=>c.Code=="PreviousWorkAmbiguous");
        Assert.Equal(new[]{"PRIOR-21","PRIOR-22"},check.Resources.Select(r=>r.Code).Order().ToArray());Assert.Empty(result.Connections);
    }

    [Theory][InlineData(130,"Ineligible")][InlineData(180,"Eligible")]
    public async Task CompletionAtSevenStillNeedsTwoHoursToNextPickup(int startMinutes,string outcome)
    {
        using var fixture=new Fixture();
        var result=await fixture.Evaluate(startMinutes);
        Assert.Equal(outcome,result.Outcome);
        var connection=Assert.Single(result.Connections);
        Assert.Equal("ActualCompletion",connection.TimeBasis); Assert.Equal(Day.AddHours(1),connection.DepartureAt);
        Assert.Equal(7200,connection.TravelSeconds); Assert.Equal((startMinutes-60)*60,connection.AvailableSeconds);
        Assert.Equal(82,connection.FromTripStopId); Assert.Equal(10.81m,connection.FromLatitude);
    }

    [Fact]
    public async Task HistoricalEndedAssignmentRemainsTheCompletionDriver()
    {
        using var f=new Fixture(); f.Assignment.IsCurrent=false; f.Assignment.EndedAt=Day.AddHours(1); await f.Db.SaveChangesAsync();
        Assert.Equal("Ineligible",(await f.Evaluate(130)).Outcome);
    }

    [Fact]
    public async Task RecordedActualOrderDeterminesEndpointInsteadOfLastPlannedStop()
    {
        using var f=new Fixture();
        f.Endpoint.PlannedSequence=1; f.Db.TripStops.Local.Single(s=>s.Id==81).PlannedSequence=2;
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(130);
        Assert.Equal("Ineligible",result.Outcome); Assert.Equal(82,Assert.Single(result.Connections).FromTripStopId);
    }

    [Theory][InlineData(true,"Eligible")][InlineData(false,"InsufficientData")]
    public async Task TiedVisitTimestampsNeedActualSequenceRatherThanId(bool sequence,string outcome)
    {
        using var f=new Fixture();
        var pickup=f.Db.TripStops.Local.Single(s=>s.Id==81); pickup.CompletedAt=f.Endpoint.CompletedAt;
        if(!sequence){pickup.ActualSequence=null;f.Endpoint.ActualSequence=null;}
        await f.Db.SaveChangesAsync();
        Assert.Equal(outcome,(await f.Evaluate(180)).Outcome);
    }

    [Fact]
    public async Task EarlyCompletionReleasesUnusedBufferEvenBeforeCompletedStatus()
    {
        using var f=new Fixture(); f.Prior.Status=TripStatus.AwaitingReconciliation; f.Routes.TransferSeconds=600;
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(100); // 07:40, before planned occupied end 08:00.
        Assert.Equal("Eligible",result.Outcome); Assert.Equal(2400,Assert.Single(result.Connections).AvailableSeconds);
    }

    [Fact]
    public async Task LateCompletionUsesActualTimeRatherThanEarlierPlan()
    {
        using var f=new Fixture(); f.Clock.Now=Day.AddMinutes(130);
        f.Prior.CompletedAt=Day.AddHours(2); f.Endpoint.CompletedAt=f.Prior.CompletedAt;
        f.Endpoint.ArrivedAt=Day.AddMinutes(110); f.Routes.TransferSeconds=1800;
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(140);
        Assert.Equal("Ineligible",result.Outcome); Assert.Equal(1200,Assert.Single(result.Connections).AvailableSeconds);
    }

    [Theory][InlineData("time")][InlineData("arrival")][InlineData("stop")][InlineData("driver")][InlineData("future")]
    public async Task MissingOrUnprovenActualDataNeverBecomesEligible(string missing)
    {
        using var f=new Fixture();
        switch(missing)
        {
            case "time": f.Prior.CompletedAt=null; break;
            case "arrival": f.Endpoint.ArrivedAt=null; break;
            case "stop": f.Db.TripStops.Remove(f.Endpoint); break;
            case "driver": f.Assignment.StartedAt=null; break;
            case "future": f.Prior.CompletedAt=Day.AddHours(4); break;
        }
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(130);
        Assert.Equal("InsufficientData",result.Outcome);
        Assert.Contains(result.Issues,i=>i.Code=="ActualCompletionData");
        var explanation=Assert.Single(result.Conditions!,c=>c.Code=="ActualCompletionData");
        Assert.Equal("PRIOR-21",Assert.Single(explanation.Resources).Code);
        Assert.Contains(missing switch {"time"=>"thiếu giờ hoàn tất thực tế","arrival"=>"thiếu giờ đến","stop"=>"thiếu hoặc sai tập điểm","driver"=>"thiếu giờ bắt đầu thực hiện","future"=>"tương lai",_=>""},explanation.Message);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task ProviderErrorOrInvalidLegsDoNotBecomeZeroTravel(bool badLegs)
    {
        using var f=new Fixture(); f.Routes.Failure=!badLegs; f.Routes.BadLegs=badLegs;
        var result=await f.Evaluate(180);
        Assert.Equal("InsufficientData",result.Outcome); Assert.Null(Assert.Single(result.Connections).TravelSeconds);
        Assert.Contains(result.Conditions!,c=>c.Code==(badLegs ? "ConnectionRoute" : "ConnectionProvider") && c.Outcome=="InsufficientData" && c.Resources.Single().Code=="PRIOR-21");
    }

    [Fact]
    public async Task LatestActualWorkWinsOverOlderHistory()
    {
        using var f=new Fixture();
        f.AddHistory(22,43,83,84,32,Day.AddMinutes(80),10.72m);
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(130);
        Assert.Equal("Eligible",result.Outcome); Assert.Equal(22,Assert.Single(result.Connections).TripId);
        // Older incomplete evidence must not block work that demonstrably occurred later.
        f.Endpoint.ArrivedAt=null; await f.Db.SaveChangesAsync();
        Assert.Equal("Eligible",(await f.Evaluate(130)).Outcome);
    }

    [Fact]
    public async Task UnfinishedWorkRetainsBufferAndOverdueProtection()
    {
        using var f=new Fixture(); f.Prior.CompletedAt=null; f.Prior.Status=TripStatus.Assigned;
        await f.PreparePriorPlan();
        f.Routes.TransferSeconds=600;
        Assert.Contains((await f.Evaluate(100)).Issues,i=>i.Code=="Overlap");
        Assert.Equal("PlannedOccupiedUntil",Assert.Single((await f.Evaluate(130)).Connections).TimeBasis);
        f.Clock.Now=Day.AddMinutes(125);
        Assert.Contains((await f.Evaluate(180)).Issues,i=>i.Code=="UnfinishedTrip");
    }

    [Fact]
    public async Task NextTripTransferStillProtectsInsertion()
    {
        using var f=new Fixture(); f.Routes.TransferSeconds=600;
        f.AddRequest(43,55,56,63,10.85m);
        var next=new Trip { Id=22,TripCode="NEXT",RequestId=43,Status=TripStatus.Assigned,
            PlannedStartAt=Day.AddMinutes(200),PlannedEndAt=Day.AddMinutes(250) };
        f.Db.Trips.Add(next);
        f.Db.TripStops.AddRange(new TripStop { Id=83,TripId=22,RequestStopId=55,StopType=StopType.Pickup,PlannedSequence=1,Latitude=10.85m,Longitude=106.69m },
            new TripStop { Id=84,TripId=22,RequestStopId=56,StopType=StopType.Delivery,PlannedSequence=2,Latitude=10.86m,Longitude=106.69m });
        f.Db.TripAssignments.Add(new TripAssignment { Id=32,TripId=22,DriverId=7,IsCurrent=true });
        await f.Db.SaveChangesAsync();
        var plan=await f.Planning.CalculateAsync(await f.Planning.LoadAsync(43,22,default),next.PlannedStartAt,default);
        next.ExecutionStartAt=plan.StartAt; next.ExecutionCompletionAt=plan.CompletionAt; next.OccupiedUntil=plan.OccupiedUntil;
        next.PlanningBasis=plan.Basis; next.PlanningSnapshot=System.Text.Json.JsonSerializer.Serialize(plan);
        await f.Db.SaveChangesAsync();
        var result=await f.Evaluate(130); // ends 09:00, occupied to 10:00; next starts 09:20 -> overlap.
        Assert.Contains(result.Issues,i=>i.Code=="Overlap");
        next.ExecutionStartAt=Day.AddMinutes(245); await f.Db.SaveChangesAsync(); // gap only 5 minutes after 10:00.
        Assert.Contains((await f.Evaluate(130)).Issues,i=>i.Code=="ConnectionTime");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly GeoApiTests.GeoFactory factory=new();
        private readonly IServiceScope scope;
        public LogisticsDbContext Db {get;}
        public Routes Routes {get;}=new();
        public Clock Clock {get;}=new() {Now=Day.AddMinutes(90)};
        public TripPlanningService Planning {get;}
        public Trip Prior=>Db.Trips.Local.Single(t=>t.Id==21);
        public TripStop Endpoint=>Db.TripStops.Local.Single(s=>s.Id==82);
        public TripAssignment Assignment=>Db.TripAssignments.Local.Single(a=>a.Id==31);
        public Fixture()
        {
            scope=factory.Services.CreateScope(); Db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            Db.VehicleTypes.Add(new VehicleType { Id=90,Code="CONNECTION",Name="Connection",IsActive=true,MaximumWeightKg=2500,MaximumVolumeM3=100 });
            Db.Drivers.Add(new Driver { Id=7,AccountId=factory.Driver.Id,DriverCode="CONNECTION",FullName="Connection",VehicleTypeId=90,
                EmploymentStatus=DriverEmploymentStatus.Active,LicenseExpiresAt=new(2031,1,1) });
            Db.WorkSchedules.Add(new WorkSchedule {Id=90,ScheduleCode="CONNECTION",PeriodStart=new(2030,1,7),PeriodEnd=new(2030,1,13),Status=WorkScheduleStatus.Published});
            Db.WorkScheduleEntries.Add(new WorkScheduleEntry {Id=90,WorkScheduleId=90,DriverId=7,EntryType=ScheduleEntryType.Shift,ShiftType=ShiftType.Morning,StartAt=Day,EndAt=Day.AddHours(8)});
            AddRequest(41,51,52,61,10.70m); AddHistory(21,42,81,82,31,Day.AddHours(1),10.81m);
            Db.SaveChanges(); Planning=new(Db,Routes,Clock);
        }
        public void AddRequest(long id,long pickup,long delivery,long cargo,decimal latitude)
        {
            Db.TransportRequests.Add(new TransportRequest {Id=id,CustomerId=1,RequestCode="CONNECTION-"+id,Status=TransportRequestStatus.Draft});
            Db.RequestStops.AddRange(new RequestStop {Id=pickup,RequestId=id,StopType=StopType.Pickup,SequenceNumber=1,Latitude=latitude,Longitude=106.69m,LocationConfirmedAt=Day},
                new RequestStop {Id=delivery,RequestId=id,StopType=StopType.Delivery,SequenceNumber=2,Latitude=latitude+.01m,Longitude=106.69m,LocationConfirmedAt=Day});
            Db.CargoLots.Add(new CargoLot {Id=cargo,RequestId=id,PickupStopId=pickup,DeliveryStopId=delivery,WeightKg=100,VolumeM3=1,Quantity=1});
        }
        public void AddHistory(long id,long request,long pickup,long delivery,long assignment,DateTimeOffset end,decimal endpoint)
        {
            AddRequest(request,pickup,delivery,delivery+100,endpoint-.01m);
            Db.Trips.Add(new Trip {Id=id,TripCode="PRIOR-"+id,RequestId=request,Status=TripStatus.Completed,
                PlannedStartAt=Day.AddMinutes(10),PlannedEndAt=Day.AddHours(1),ActualStartAt=Day.AddMinutes(10),CompletedAt=end});
            Db.TripStops.AddRange(new TripStop {Id=pickup,TripId=id,RequestStopId=pickup,StopType=StopType.Pickup,PlannedSequence=1,
                ActualSequence=1,Status=TripStopStatus.Completed,ArrivedAt=Day.AddMinutes(10),CompletedAt=Day.AddMinutes(30),Latitude=endpoint-.01m,Longitude=106.69m},
                new TripStop {Id=delivery,TripId=id,RequestStopId=delivery,StopType=StopType.Delivery,PlannedSequence=2,
                    ActualSequence=2,Status=TripStopStatus.Completed,ArrivedAt=end.AddMinutes(-5),CompletedAt=end,Latitude=endpoint,Longitude=106.69m});
            Db.TripAssignments.Add(new TripAssignment {Id=assignment,TripId=id,DriverId=7,AssignedAt=Day,StartedAt=Day.AddMinutes(10),IsCurrent=true});
        }
        public async Task PreparePriorPlan()
        {
            var plan=await Planning.CalculateAsync(await Planning.LoadAsync(Prior.RequestId,Prior.Id,default),Prior.PlannedStartAt,default);
            Prior.ExecutionStartAt=plan.StartAt; Prior.ExecutionCompletionAt=plan.CompletionAt; Prior.OccupiedUntil=plan.OccupiedUntil;
            Prior.PlanningBasis=plan.Basis; Prior.PlanningSnapshot=System.Text.Json.JsonSerializer.Serialize(plan);
            await Db.SaveChangesAsync();
        }
        public async Task<DriverPlanningResult> Evaluate(int minute) => (await Planning.RequestCandidatesAsync(41,Day.AddMinutes(minute),default)).Single();
        public void Dispose(){scope.Dispose();factory.Dispose();}
    }
    private sealed class Clock : TimeProvider {public DateTimeOffset Now;public override DateTimeOffset GetUtcNow()=>Now;}
    private sealed class Routes : IRoutingService
    {
        public double TransferSeconds=7200; public bool Failure; public bool BadLegs;
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken token)
        {
            bool transfer=points[0].Latitude>10.805 && points[^1].Latitude<10.75;
            if(transfer && Failure)throw new GeoProviderException(GeoFailure.Timeout);
            var seconds=transfer ? TransferSeconds : 600;
            return Task.FromResult(new RouteCalculationResult(1000,seconds,points)
                {Legs=transfer && BadLegs ? [] : [new RouteLegResult(1000,seconds)]});
        }
    }
}
