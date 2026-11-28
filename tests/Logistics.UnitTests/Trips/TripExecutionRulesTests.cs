using Logistics.Application.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.UnitTests.Trips;

public sealed class TripExecutionRulesTests
{
    [Theory]
    [InlineData(100,100,100,100,null,true)]
    [InlineData(70,70,100,100,"thiếu tại nguồn",true)]
    [InlineData(50,50,70,70,"khách nhận một phần",true)]
    [InlineData(70,70,70,70,null,true)]
    [InlineData(0,0,70,70,"không giao được",true)]
    [InlineData(0,0,70,70,null,false)]
    [InlineData(-1,0,100,100,"sai",false)]
    [InlineData(101,100,100,100,"sai",false)]
    [InlineData(71,70,70,70,"vượt nhận",false)]
    [InlineData(50,71,70,70,"vượt kg",false)]
    [InlineData(0,1,100,100,"mâu thuẫn",false)]
    [InlineData(1,0,100,100,"thiếu kg",false)]
    [InlineData(50,50,70,70,null,false)]
    public void ActualQuantityAndWeightRespectPlanReceiptAndReasons(int q,int kg,int available,int availableKg,string? reason,bool valid)
        => Assert.Equal(valid, ExecutionRules.ValidateActual(new(1,q,kg,reason),100,100,available,availableKg) is null);

    [Fact]
    public void DecimalPrecisionIsValidatedBeforeDatabaseRounding()
        => Assert.NotNull(ExecutionRules.ValidateActual(new(1,0.0001m,1,"test"),100,100,100,100));

    [Fact]
    public void CompanyCoordinateCannotBeAssumedFromAnAddress()
    {
        Assert.False(new CompanyHandoverOptions().Verified);
        Assert.False(new CompanyHandoverOptions { Latitude=0,Longitude=0,VerificationSource="test" }.Verified);
        Assert.False(new CompanyHandoverOptions { Latitude=10,Longitude=106 }.Verified);
        Assert.True(new CompanyHandoverOptions { Latitude=10,Longitude=106,VerificationSource="synthetic fixture" }.Verified);
    }
}
