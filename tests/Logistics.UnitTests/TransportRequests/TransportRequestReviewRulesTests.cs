using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.TransportRequests;

public sealed class TransportRequestReviewRulesTests
{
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
    [InlineData(500, true)] [InlineData(501, false)]
    public void ReasonUsesUtf16Units(int length, bool valid)
        => Assert.Equal(valid, TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = new string('x', length) }).Count == 0);

    [Fact]
    public void EmojiBoundaryAndTrim()
    {
        var reason = string.Concat(Enumerable.Repeat("😀",250));
        Assert.Empty(TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = " \u00a0"+reason+"\t" }));
        Assert.Contains("Reason", TransportRequestReviewRules.ValidateAction(new RejectTransportRequestRequest { RowVersion = 0, Reason = reason+"x" }).Keys);
    }

    [Fact]
    public void ExpiredTimesAreWarningsWithNoMutation()
    {
        var now=DateTimeOffset.UtcNow;
        var request=new TransportRequest { RequestedPickupAt=now.AddHours(-2), GeographicStatus=GeographicStatus.OutsideWarning };
        request.Stops.Add(new RequestStop { Id=42,WindowStartAt=now.AddHours(-1),WindowEndAt=now.AddMinutes(-1) });
        var warnings=TransportRequestReviewRules.Warnings(request,now);
        Assert.Contains(warnings,w=>w.Code=="RequestedTimeElapsed" && w.StopIds.Contains(42));
        Assert.Contains(warnings,w=>w.Code=="OutsideServiceArea");
        Assert.Equal(now.AddHours(-2),request.RequestedPickupAt);
    }
}
