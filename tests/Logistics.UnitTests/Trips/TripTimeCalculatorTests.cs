using Logistics.Application.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.UnitTests.Trips;

public sealed class TripTimeCalculatorTests
{
    [Theory]
    [InlineData("0.001",1200)][InlineData("499.999",1200)][InlineData("500",1800)]
    [InlineData("500.001",1800)][InlineData("999.999",1800)][InlineData("1000",2400)]
    [InlineData("1000.001",2400)][InlineData("1499.999",2400)][InlineData("1500",3600)]
    [InlineData("1500.001",3600)][InlineData("2500",3600)]
    public void HandlingBands(string weight, double seconds) => Assert.Equal(seconds,
        TripTimeCalculator.HandlingSeconds(decimal.Parse(weight, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory][InlineData(null)][InlineData("0")][InlineData("-1")][InlineData("2500.001")]
    public void UnknownHandlingNeverBecomesZero(string? weight) => Assert.Null(TripTimeCalculator.HandlingSeconds(
        weight is null ? null : decimal.Parse(weight, System.Globalization.CultureInfo.InvariantCulture)));

    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2030-01-07T06:00:00+07:00");
    private static readonly (long, string, decimal?)[] Stops = [(1, "Pickup", 500m), (2, "Pickup", 100m), (3, "Delivery", 600m)];
    private static readonly PlannedLeg[] Legs = [new(1,2,123,600.125),new(2,3,234,900.375)];

    [Fact]
    public void MultipleStopsFinishAtLastDeliveryWithOneBuffer()
    {
        var r = TripTimeCalculator.Calculate("basis", Stops, Legs, Start, null, "test");
        Assert.Equal("Calculated",r.Outcome);
        Assert.Equal(4800,r.HandlingSeconds); Assert.Equal(1500.5,r.TravelSeconds);
        Assert.Equal(Start.AddSeconds(6300.5),r.CompletionAt);
        Assert.Equal(1800,r.BufferSeconds); Assert.Equal(2,r.PolicyVersion);
        Assert.Equal(r.CompletionAt!.Value.AddMinutes(30),r.OccupiedUntil);
        Assert.Equal(r.CompletionAt,r.Stops[^1].DepartureAt);
        Assert.Equal(Start.AddSeconds(2400.125),r.Stops[1].ArrivalAt);
        Assert.Contains(r.Issues,i=>i.Code=="NoDesiredDelivery");
    }

    [Fact]
    public void BackwardUsesExecutionDurationWithoutBuffer()
    {
        var desired=Start.AddSeconds(6300.5);
        var r=TripTimeCalculator.Calculate("basis",Stops,Legs,null,desired,"test");
        Assert.Equal(Start,r.StartAt); Assert.Equal(desired,r.CompletionAt);
        Assert.Equal(0,r.DeliveryDifferenceSeconds);
    }

    [Fact]
    public void ExplicitStartDoesNotMoveToMeetDesiredTime()
    {
        var r=TripTimeCalculator.Calculate("basis",Stops,Legs,Start,Start.AddHours(1),"test");
        Assert.Equal(Start,r.StartAt); Assert.Equal(2700.5,r.DeliveryDifferenceSeconds);
    }

    [Fact]
    public void NoAnchorOnlyReportsDuration()
    {
        var r=TripTimeCalculator.Calculate("basis",Stops,Legs,null,null,"test");
        Assert.Null(r.CompletionAt); Assert.NotNull(r.TravelSeconds);
        Assert.All(r.Stops,s=>Assert.Null(s.ArrivalAt));
        Assert.Contains(r.Issues,i=>i.Code=="NoAnchor");
    }

    [Fact]
    public void MissingLegAndUnknownWeightsNeverBecomeFeasible()
    {
        Assert.Equal("InsufficientData",TripTimeCalculator.Calculate("basis",Stops,[],Start,null,"test").Outcome);
        Assert.Equal("InsufficientData",TripTimeCalculator.Calculate("basis",[(1,"Pickup",null),(2,"Delivery",0)],
            [new(1,2,0,0)],Start,null,"test").Outcome);
    }

    [Fact]
    public void DoesNotReorderInterleavedStops()
    {
        var r=TripTimeCalculator.Calculate("basis",[(1,"Pickup",100),(2,"Delivery",100),(3,"Pickup",100)],Legs,Start,null,"test");
        Assert.Equal("InsufficientData",r.Outcome);
    }

    [Fact]
    public void ShiftUsesCompletionAndConflictUsesOccupiedEnd()
    {
        var start=Start.AddHours(7); var completion=start.AddMinutes(30); var occupied=completion.AddHours(1);
        Assert.True(TripTimeCalculator.FitsShift(start,completion,Start,Start.AddHours(8)));
        Assert.False(TripTimeCalculator.FitsShift(start,occupied,Start,Start.AddHours(8)));
        Assert.True(TripTimeCalculator.Overlaps(start,occupied,completion,occupied.AddHours(1)));
        Assert.False(TripTimeCalculator.Overlaps(start,occupied,occupied,occupied.AddHours(1)));
    }
}
