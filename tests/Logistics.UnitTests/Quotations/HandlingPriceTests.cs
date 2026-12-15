using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.TransportRequests;
namespace Logistics.UnitTests.Quotations;
public sealed class HandlingPriceTests
{
    private static readonly HandlingTariffResponse Tariff=new(1,DateTimeOffset.Parse("2026-12-15T00:00:00+07:00"),[new(500,150000),new(1000,250000),new(1500,350000),new(2000,450000),new(2500,550000)]);
    private static HandlingPoint P(long id,string? provider="COMPANY")=>new(id,(int)id,id==1?"Pickup":"Delivery","Điểm mẫu "+id,provider);
    [Theory]
    [InlineData("0.001",150000)][InlineData("499.999",150000)][InlineData("500",150000)][InlineData("500.001",250000)]
    [InlineData("999.999",250000)][InlineData("1000",250000)][InlineData("1000.001",350000)]
    [InlineData("1499.999",350000)][InlineData("1500",350000)][InlineData("1500.001",450000)]
    [InlineData("1999.999",450000)][InlineData("2000",450000)][InlineData("2000.001",550000)][InlineData("2499.999",550000)][InlineData("2500",550000)]
    public void ExactBandUsesUnroundedPointKg(string kg,int price)
    {
        var result=HandlingPriceCalculator.Calculate([P(1),P(2,"CUSTOMER")],[new(1,1,2,decimal.Parse(kg,System.Globalization.CultureInfo.InvariantCulture))],Tariff);
        Assert.Equal(price,result.TotalVnd);Assert.Equal(0,result.Points[1].PriceVnd);
    }
    [Fact] public void AcceptanceExampleAggregatesLotsAtEachPointBeforeLookup()
    {
        var result=HandlingPriceCalculator.Calculate([P(1),P(2,"CUSTOMER") with {Type="Pickup"},P(3)],
            [new(1,1,3,600),new(2,1,3,400),new(3,2,3,500)],Tariff);
        Assert.Equal(new decimal[]{250000,0,350000},result.Points.Select(p=>p.PriceVnd));Assert.Equal(600000,result.TotalVnd);
        Assert.Equal(new decimal[]{1000,500,1500},result.Points.Select(p=>p.WeightKg));
    }
    [Fact] public void OnePickupManyDeliveriesAndReorderingKeepIdentity()
    {
        HandlingPoint[] points=[P(1),P(2),P(3)];HandlingLot[] lots=[new(1,1,2,600),new(2,1,3,400)];
        var a=HandlingPriceCalculator.Calculate(points,lots,Tariff);var b=HandlingPriceCalculator.Calculate(points.Reverse().ToArray(),lots,Tariff);
        Assert.Equal(650000,a.TotalVnd);Assert.Equal(a.TotalVnd,b.TotalVnd);
        Assert.Equal(a.Points.OrderBy(p=>p.StopId),b.Points.OrderBy(p=>p.StopId));
    }
    [Theory][InlineData(null)][InlineData("0")][InlineData("-1")][InlineData("2500.001")]
    public void MissingZeroOrOutOfRangeDoesNotInventPrice(string? value)
    {
        var kg=value is null?(decimal?)null:decimal.Parse(value,System.Globalization.CultureInfo.InvariantCulture);
        var ex=Assert.Throws<ValidationException>(()=>HandlingPriceCalculator.Calculate([P(1),P(2)],[new(1,1,2,kg)],Tariff));
        Assert.Contains("Stops[0].WeightKg",ex.Errors.Keys);
    }
    [Fact] public void MissingChoiceIsNotDefaulted()
    {
        var ex=Assert.Throws<ValidationException>(()=>HandlingPriceCalculator.Calculate([P(1,null),P(2)],[new(1,1,2,10)],Tariff));
        Assert.Contains("Stops[0].HandlingProvider",ex.Errors.Keys);
        var draft=new CreateTransportRequestDraftRequest{Stops=[new(){ClientKey=Guid.NewGuid(),HandlingProvider=null}]};
        Assert.Contains("Stops[0].HandlingProvider",TransportRequestDraftValidator.Validate(draft).Keys);
    }
    [Fact] public void AllCustomerNeedsNoTariffAndNeverAddsCharge()
    {
        var result=HandlingPriceCalculator.Calculate([P(1,"CUSTOMER"),P(2,"CUSTOMER")],[new(1,1,2,5000)],null);
        Assert.Equal(0,result.TotalVnd);Assert.Null(result.TariffId);Assert.All(result.Points,p=>Assert.Null(p.ThroughKg));
    }
    [Theory][InlineData(0,100)][InlineData(500,-1)][InlineData(500,0)][InlineData(500,1.5)]
    public void InvalidBandValuesFail(decimal kg,decimal price)=>Assert.NotEmpty(HandlingPriceCalculator.ValidateBands([new(kg,price)]));
    [Fact] public void UpperBoundsMustIncreaseAndPriceCannotDecrease()
    {
        Assert.NotEmpty(HandlingPriceCalculator.ValidateBands([new(500,100),new(500,200)]));
        Assert.NotEmpty(HandlingPriceCalculator.ValidateBands([new(1000,100),new(500,200)]));
        Assert.NotEmpty(HandlingPriceCalculator.ValidateBands([new(500,200),new(1000,100)]));
        Assert.Empty(HandlingPriceCalculator.ValidateBands([new(500,100),new(1000,100)]));
    }
}
