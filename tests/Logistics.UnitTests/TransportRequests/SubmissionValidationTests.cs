using Logistics.Application.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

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
