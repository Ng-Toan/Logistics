using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

public sealed class VietnamContactPhoneTests
{
    [Theory]
    [InlineData("0901234567","0901234567")]
    [InlineData("+84 90.123-4567","0901234567")]
    [InlineData("(028) 3822 1234","02838221234")]
    [InlineData("+84 (24) 3822-1234","02438221234")]
    [InlineData("0274 382 1234","02743821234")]
    public void ContactDtoNormalizesBothStylesAndDraftValidatorAcceptsThem(string typed,string expected)
    {
        var stop=Stop(typed); Assert.Equal(expected,stop.ContactPhone);
        var errors=TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest { CustomerId=1,Stops=[stop] });
        Assert.DoesNotContain("Stops[0].ContactPhone",errors.Keys);
    }
    [Theory]
    [InlineData("123456789")][InlineData("01234567890")][InlineData("+1 202 555 0123")]
    [InlineData("+840901234567")][InlineData("090123456")][InlineData("09012345678")]
    [InlineData("02000000000")][InlineData("02412345678")]
    [InlineData("0901234567 ext 2")][InlineData("09012\t34567")][InlineData("09012\n34567")]
    public void ServerValidationRejectsInvalidContactWithoutDependingOnWpf(string typed)
    {
        var errors=TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest { CustomerId=1,Stops=[Stop(typed)] });
        Assert.Contains("Stops[0].ContactPhone",errors.Keys);
    }
    private static RequestStopInput Stop(string phone)=>new() { ClientKey=Guid.NewGuid(),StopType="PICKUP",SequenceNumber=1,
        ContactName="Liên hệ tổng hợp",ContactPhone=phone,Address="Địa chỉ thử nghiệm",Latitude=10,Longitude=106 };
}
