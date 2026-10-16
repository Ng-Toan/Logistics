using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

public sealed class ResponseCorrelationTests
{
    [Fact]
    public void Correlation_UsesActualPersistedId_NotSequenceOrResponsePosition()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var lot = Guid.NewGuid();
        var root = new TransportRequestSummaryResponse(1, "REQ000001", 1, "Fixture", "Draft", "Manual", "Normal",
            10, 0, 1, 1, 1, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var response = new TransportRequestDetailResponse(root, "fixture@example.invalid", true, true, null,
            "InArea", null, null, null,
            [new(22, null, "Delivery", 999, "B", "0901234567", "Địa chỉ B", 10m, 106m, null, null, null),
             new(11, null, "Pickup", 555, "A", "0901234567", "Địa chỉ A", 10m, 106m, null, null, null)],
            [new(33, "LOT000033", "Fixture", 11, 22, 1m, "kiện", 10m, null, null, null)]);
        var result = TransportRequestResponseCorrelation.Apply(response,
            new Dictionary<long, Guid> { [11] = a, [22] = b }, new Dictionary<long, Guid> { [33] = lot });
        Assert.Equal(b, result.Stops[0].ClientKey); Assert.Equal(a, result.Stops[1].ClientKey);
        Assert.Equal(lot, result.CargoLots[0].ClientKey);
        Assert.Equal(11, result.CargoLots[0].PickupStopId); Assert.Equal(22, result.CargoLots[0].DeliveryStopId);
    }
}
