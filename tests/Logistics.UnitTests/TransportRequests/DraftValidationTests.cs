using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

public sealed class DraftValidationTests
{
    private static RequestStopInput Stop(Guid key, string type, int order,
        decimal latitude = 10.772530m, DateTimeOffset? start = null,
        DateTimeOffset? end = null) => new()
    {
        ClientKey = key, StopType = type, SequenceNumber = order,
        HandlingProvider = "CUSTOMER", ContactName = "Người liên hệ", ContactPhone = "0901234567",
        Address = "Địa chỉ thử nghiệm", Latitude = latitude, Longitude = 106.698036m,
        WindowStartAt = start, WindowEndAt = end
    };

    private static CargoLotInput Lot(Guid pickup, Guid delivery,
        decimal weight = 100m, decimal? volume = null) => new()
    {
        CargoName = "Lô hàng", Unit = "kiện", Quantity = 10m,
        WeightKg = weight, VolumeM3 = volume,
        PickupStopKey = pickup, DeliveryStopKey = delivery
    };

    [Fact]
    public void EmptyDraft_IsAllowedForEligibleCustomerCheckedByService()
    {
        Assert.Empty(TransportRequestDraftValidator.Validate(
            new CreateTransportRequestDraftRequest { CustomerId = 1 }));
    }

    [Fact]
    public void MultipleLots_CanSharePickupAndUseDifferentDeliveries()
    {
        var pickup = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var input = new CreateTransportRequestDraftRequest
        {
            CustomerId = 1,
            Stops = [Stop(pickup, "PICKUP", 1), Stop(first, "DELIVERY", 2), Stop(second, "DELIVERY", 3)],
            CargoLots = [Lot(pickup, first), Lot(pickup, second, 20m, 0.2m)]
        };
        Assert.Empty(TransportRequestDraftValidator.Validate(input));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CargoLink_MustExistInSamePayloadAndHaveCorrectKind(bool wrongKind)
    {
        var pickup = Guid.NewGuid(); var delivery = Guid.NewGuid();
        var errors = TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest
        {
            CustomerId = 1,
            Stops = [Stop(pickup, "PICKUP", 1), Stop(delivery, "DELIVERY", 2)],
            CargoLots = [Lot(wrongKind ? delivery : Guid.NewGuid(), delivery)]
        });
        Assert.Contains("CargoLots[0].PickupStopKey", errors.Keys);
    }

    [Fact]
    public void DuplicateSequence_IsRejected()
    {
        var errors = TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest
        {
            CustomerId = 1,
            Stops = [Stop(Guid.NewGuid(), "PICKUP", 1), Stop(Guid.NewGuid(), "DELIVERY", 1)]
        });
        Assert.Contains("Stops", errors.Keys);
    }

    [Fact]
    public void Coordinates_AreNotSilentlyRoundedToDatabasePrecision()
    {
        var errors = TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest
        {
            CustomerId = 1, Stops = [Stop(Guid.NewGuid(), "PICKUP", 1, 10.1234567m)]
        });
        Assert.Contains("Stops[0].Latitude", errors.Keys);
    }

    [Fact]
    public void LegacyStopWindow_IsIgnored()
    {
        var errors = TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest
        {
            CustomerId = 1,
            Stops = [Stop(Guid.NewGuid(), "PICKUP", 1, start: DateTimeOffset.UtcNow)]
        });
        Assert.DoesNotContain("Stops[0].WindowEndAt", errors.Keys);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.0001")]
    [InlineData("100000000000")]
    public void Weight_MustFitPositiveNumeric14_3(string text)
    {
        var pickup = Guid.NewGuid(); var delivery = Guid.NewGuid();
        var errors = TransportRequestDraftValidator.Validate(new CreateTransportRequestDraftRequest
        {
            CustomerId = 1,
            Stops = [Stop(pickup, "PICKUP", 1), Stop(delivery, "DELIVERY", 2)],
            CargoLots = [Lot(pickup, delivery, decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture))]
        });
        Assert.Contains("CargoLots[0].WeightKg", errors.Keys);
    }

    [Fact]
    public void Update_RequiresVersionEvenForEmptyDraft()
    {
        Assert.Contains("RowVersion", TransportRequestDraftValidator.Validate(
            new UpdateTransportRequestDraftRequest { CustomerId = 1 }).Keys);
    }
}
