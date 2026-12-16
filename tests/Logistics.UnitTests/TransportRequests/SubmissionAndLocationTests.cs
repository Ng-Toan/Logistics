using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.TransportRequests;

public sealed class SubmissionValidationTests
{
    private static TransportRequest Ready()
    {
        var request = new TransportRequest { Id = 1 };
        request.Stops.Add(new RequestStop { Id = 11, RequestId = 1, SequenceNumber = 1, StopType = StopType.Pickup, LocationConfirmedAt = DateTimeOffset.UtcNow });
        request.Stops.Add(new RequestStop { Id = 12, RequestId = 1, SequenceNumber = 2, StopType = StopType.Delivery, LocationConfirmedAt = DateTimeOffset.UtcNow });
        request.CargoLots.Add(new CargoLot { Id = 21, RequestId = 1, PickupStopId = 11, DeliveryStopId = 12 });
        return request;
    }
    [Fact] public void CompleteGraph_CanPassReadiness() => Assert.Empty(TransportRequestSubmissionValidator.Validate(Ready()));
    [Fact] public void CoordinatesWithoutAcknowledgement_CannotSubmit()
    {
        var request = Ready(); request.Stops.First().LocationConfirmedAt = null;
        Assert.Contains("StopsById[11].LocationConfirmedAt", TransportRequestSubmissionValidator.Validate(request).Keys);
    }
    [Fact] public void Reordering_DoesNotChangeLotLinks()
    {
        var request = Ready(); request.Stops.First().SequenceNumber = 7; request.Stops.Last().SequenceNumber = 8;
        Assert.Empty(TransportRequestSubmissionValidator.Validate(request));
        Assert.Equal(11, request.CargoLots.Single().PickupStopId);
    }
    [Fact] public void WrongTypeOrForeignRequest_CannotSubmit()
    {
        var request = Ready(); request.Stops.First().RequestId = 2;
        Assert.Contains("CargoLotsById[21].Stops", TransportRequestSubmissionValidator.Validate(request).Keys);
        request.Stops.First().RequestId = 1; request.CargoLots.Single().PickupStopId = 12;
        Assert.Contains("CargoLotsById[21].Stops", TransportRequestSubmissionValidator.Validate(request).Keys);
    }
    [Fact] public void EmptyDraft_CannotSubmit() => Assert.NotEmpty(TransportRequestSubmissionValidator.Validate(new()));
}

public sealed class LocationReceiptTests
{
    private sealed class Area(bool? inside) : IServiceAreaValidator
    { public ServiceAreaResult Validate(GeoCoordinate point) => new(point, inside, null, "test"); }
    private static RequestLocationConfirmationService Service(bool? inside = true) => new(
        Options.Create(new JwtOptions { SigningKey = "test-only-key-at-least-32-characters" }), new Area(inside), TimeProvider.System);
    [Fact] public void Receipt_BindsIdentityAddressAndCoordinates()
    {
        var service = Service(); var key = Guid.NewGuid();
        var receipt = service.Confirm(new() { ClientKey = key, Address = "Địa chỉ đã xác nhận", Latitude = 10m, Longitude = 106m });
        Assert.True(service.Validate(new() { ClientKey = key, Address = "Địa chỉ đã xác nhận", Latitude = 10m, Longitude = 106m, LocationConfirmationToken = receipt.Token }) <= DateTimeOffset.UtcNow);
        Assert.Throws<BadRequestException>(() => service.Validate(new() { ClientKey = key, Address = "Địa chỉ khác", Latitude = 10m, Longitude = 106m, LocationConfirmationToken = receipt.Token }));
        Assert.Throws<BadRequestException>(() => service.Validate(new() { ClientKey = Guid.NewGuid(), Address = "Địa chỉ đã xác nhận", Latitude = 10m, Longitude = 106m, LocationConfirmationToken = receipt.Token }));
    }
    [Fact] public void ForgedFlagOrToken_IsNotAccepted() => Assert.Throws<BadRequestException>(() => Service().Validate(new() { LocationConfirmationToken = "fake" }));
    [Fact] public void UnavailableArea_DoesNotIssueReceipt() => Assert.Throws<GeoProviderException>(() => Service(null).Confirm(new() { ClientKey = Guid.NewGuid(), Address = "Địa chỉ thử nghiệm", Latitude = 10m, Longitude = 106m }));
    [Fact] public void OutsideArea_RemainsOutsideWarning() => Assert.False(Service(false).Confirm(new() { ClientKey = Guid.NewGuid(), Address = "Địa chỉ thử nghiệm", Latitude = 10m, Longitude = 106m }).IsInServiceArea);
}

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
