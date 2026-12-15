using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.TransportRequests;

public sealed class TransportRequestReviewRulesTests
{
    private static TransportRequest HandlingRequest(string? pickup,string? delivery)
    {
        var at=DateTimeOffset.Parse("2026-12-15T00:00:00Z");
        return new TransportRequest { Id=7,CustomerId=1,RowVersion=1,Status=TransportRequestStatus.PendingReview,TotalWeightKg=500,
            Stops=[new(){Id=1,RequestId=7,StopType=StopType.Pickup,SequenceNumber=1,ContactName="Người gửi",ContactPhone="0901234567",Address="Địa chỉ lấy mẫu",Latitude=10,Longitude=106,LocationConfirmedAt=at,HandlingProvider=pickup},
                new(){Id=2,RequestId=7,StopType=StopType.Delivery,SequenceNumber=2,ContactName="Người nhận",ContactPhone="0901234567",Address="Địa chỉ giao mẫu",Latitude=10,Longitude=106,LocationConfirmedAt=at,HandlingProvider=delivery}],
            CargoLots=[new(){Id=3,RequestId=7,PickupStopId=1,DeliveryStopId=2,CargoName="Hàng mẫu",Quantity=1,Unit="kiện",WeightKg=500}] };
    }
    [Theory]
    [InlineData("COMPANY","CUSTOMER")][InlineData("CUSTOMER","COMPANY")]
    public void ApprovalPreservesTheHandlingChoicesAlreadyStoredAtEachPoint(string pickup,string delivery)
    {
        var request=HandlingRequest(pickup,delivery);Assert.Empty(TransportRequestReviewRules.ValidateApproval(request));
        Assert.Equal(pickup,request.Stops.First().HandlingProvider);Assert.Equal(delivery,request.Stops.Last().HandlingProvider);
    }
    [Fact] public void ApprovalRejectsAnInvalidStoredHandlingChoiceAtItsExactField()
    {
        var errors=TransportRequestReviewRules.ValidateApproval(HandlingRequest("INVALID","CUSTOMER"));
        Assert.Contains("Stops[0].HandlingProvider",errors.Keys);Assert.DoesNotContain("Stops[1].HandlingProvider",errors.Keys);
    }
    [Fact] public void ApprovalOfHistoricalMissingChoicesDoesNotInventProviderOrBlockUnrelatedAction()
    {
        var request=HandlingRequest(null,null);Assert.Empty(TransportRequestReviewRules.ValidateApproval(request));Assert.All(request.Stops,s=>Assert.Null(s.HandlingProvider));
    }
    [Theory]
    [InlineData(null)] [InlineData(-1L)]
    public void VersionRequiredAndNonnegative(long? version)
        => Assert.Contains("RowVersion", TransportRequestReviewRules.ValidateAction(new ApproveTransportRequestRequest { RowVersion = version }).Keys);

    [Theory]
    [InlineData(0L)] [InlineData(long.MaxValue)]
    public void VersionBoundaries(long version)
        => Assert.Empty(TransportRequestReviewRules.ValidateAction(new DeleteTransportRequestDraftRequest { RowVersion = version }));

    [Theory]
    [InlineData("")] [InlineData(" \t\r\n\u00a0\u2003\u3000")]
    public void RejectRequiresNonWhitespace(string reason)
        => Assert.Contains("Reason", TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = reason }).Keys);

    [Theory]
    [InlineData(4, false)] [InlineData(5, true)] [InlineData(9, true)] [InlineData(10, true)] [InlineData(500, true)] [InlineData(501, false)]
    public void ReasonUsesUtf16Units(int length, bool valid)
        => Assert.Equal(valid, TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = new string('x', length) }).Count == 0);

    [Fact]
    public void EmojiBoundaryAndTrim()
    {
        var reason = string.Concat(Enumerable.Repeat("😀",249)) + "Áa";
        Assert.Empty(TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = " \u00a0"+reason+"\t" }));
        Assert.Contains("Reason", TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = reason+"x" }).Keys);
    }

    [Theory]
    [InlineData("1234567890", false)] [InlineData("١٢٣٤٥٦٧٨٩٠", false)]
    [InlineData("----------", false)] [InlineData("😀😀😀😀😀", false)]
    [InlineData(" \t123456789\n ", false)] [InlineData("  Thiếu địa chỉ giao hàng  ", true)]
    [InlineData("Không đủ\nhàng để giao", true)] [InlineData("123456789Á", true)]
    [InlineData("  Trễ hàng  ", true)] [InlineData("  Trễ  ", false)] [InlineData("12345", false)]
    public void ReasonRequiresLettersAfterTrim(string reason, bool valid)
        => Assert.Equal(valid, TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = reason }).Count == 0);

    [Fact]
    public void ExpiredTimesAreWarningsWithNoMutation()
    {
        var now=DateTimeOffset.UtcNow;
        var request=new TransportRequest { RequestedPickupAt=now.AddHours(-2), GeographicStatus=GeographicStatus.OutsideWarning };
        request.Stops.Add(new RequestStop { Id=42,WindowStartAt=now.AddHours(-1),WindowEndAt=now.AddMinutes(-1) });
        var warnings=TransportRequestReviewRules.Warnings(request,now);
        Assert.Contains(warnings,w=>w.Code=="RequestedTimeElapsed" && w.StopIds.Count==0);
        Assert.Contains(warnings,w=>w.Code=="OutsideServiceArea");
        Assert.Equal(now.AddHours(-2),request.RequestedPickupAt);
    }
}
