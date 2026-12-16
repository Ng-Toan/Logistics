using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using System.ComponentModel.DataAnnotations;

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

public sealed class FutureTimeValidationTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-10-16T03:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("2026-10-15T23:59:00+07:00", false)]
    [InlineData("2026-10-16T09:59:00+07:00", false)]
    [InlineData("2026-10-16T10:01:00+07:00", true)]
    [InlineData("2026-10-17T00:00:00+07:00", true)]
    [InlineData(null, true)]
    public void HeaderTimesUseClockAndLegacyStopTimesAreIgnored(string? value, bool valid)
    {
        var at = value is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(value);
        var request = new CreateTransportRequestDraftRequest
        {
            CustomerId = 1, RequestedPickupAt = at, RequestedDeliveryAt = at?.AddHours(1),
            Stops = [new RequestStopInput { ClientKey = Guid.NewGuid(), StopType = "PICKUP", SequenceNumber = 1,
                HandlingProvider = "CUSTOMER", ContactName = "Fixture", ContactPhone = "0901234567", Address = "Fixture address",
                Latitude = 10, Longitude = 106, WindowStartAt = at, WindowEndAt = at?.AddHours(1) }]
        };
        var errors = TransportRequestDraftValidator.Validate(request, new Clock());
        Assert.Equal(!valid, errors.ContainsKey("RequestedPickupAt"));
        Assert.False(errors.ContainsKey("Stops[0].WindowStartAt"));
        if (valid) Assert.Empty(errors);
    }

    [Fact]
    public void SaveValidation_RechecksClockAfterFormOpened()
    {
        var clock = new Clock();
        var input = new UpdateTransportRequestDraftRequest
        { CustomerId = 1, RowVersion = 1, RequestedPickupAt = clock.Now.AddMinutes(1), RequestedDeliveryAt = clock.Now.AddMinutes(2) };
        Assert.Empty(TransportRequestDraftValidator.Validate(input, clock));
        clock.Now = clock.Now.AddMinutes(3);
        var errors = TransportRequestDraftValidator.Validate(input, clock);
        Assert.Contains("RequestedPickupAt", errors.Keys);
        Assert.Contains("RequestedDeliveryAt", errors.Keys);
    }
}

public sealed class RequestedTimeValidationTests
{
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("2026-10-20T08:00:00+07:00", null, true)]
    [InlineData(null, "2026-10-20T06:00:00+07:00", true)]
    [InlineData("2026-10-20T08:00:00+07:00", "2026-10-20T06:00:00+07:00", false)]
    [InlineData("2026-10-20T08:00:00+07:00", "2026-10-20T08:00:00+07:00", false)]
    [InlineData("2026-10-20T08:00:00+07:00", "2026-10-20T09:00:00+07:00", true)]
    [InlineData("2026-10-20T23:00:00+07:00", "2026-10-21T01:00:00+07:00", true)]
    [InlineData("2026-10-20T08:00:00+07:00", "2026-10-20T01:00:00Z", false)]
    public void CreateAndUpdate_CompareInstantsAndAllowMissingTimes(string? pickup, string? delivery, bool valid)
    {
        var pickupAt = pickup is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(pickup);
        var deliveryAt = delivery is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(delivery);
        TransportRequestDraftInput[] inputs =
        [
            new CreateTransportRequestDraftRequest { CustomerId = 1, RequestedPickupAt = pickupAt, RequestedDeliveryAt = deliveryAt },
            new UpdateTransportRequestDraftRequest { CustomerId = 1, RowVersion = 0, RequestedPickupAt = pickupAt, RequestedDeliveryAt = deliveryAt }
        ];
        foreach (var input in inputs)
        {
            var errors = TransportRequestDraftValidator.Validate(input);
            Assert.Equal(!valid, errors.ContainsKey(nameof(input.RequestedDeliveryAt)));
            if (valid) Assert.Empty(errors);
        }
    }
}

public sealed class RequestNameValidationTests
{
    [Theory]
    [InlineData("A", false)] [InlineData("123", false)] [InlineData("---", false)]
    [InlineData("A1", true)] [InlineData("  Hàng hóa  ", true)] [InlineData("A\u0301", false)]
    public void SharedDtoAndDraftRulesPointToTheSameFieldWithoutMutatingLinks(string name, bool valid)
    {
        var key = Guid.NewGuid();
        var stop = new RequestStopInput { ClientKey = key, ContactName = name };
        var lot = new CargoLotInput { CargoName = name, PickupStopKey = key, DeliveryStopKey = Guid.NewGuid() };
        foreach (var (input, field) in new (object, string)[] { (stop, "ContactName"), (lot, "CargoName") })
        {
            var errors = new List<ValidationResult>(); Validator.TryValidateObject(input, new(input), errors, true);
            Assert.Equal(valid, !errors.Any(e => e.MemberNames.Contains(field)));
        }
        var draft = new CreateTransportRequestDraftRequest { Stops = [stop], CargoLots = [lot] };
        var result = TransportRequestDraftValidator.Validate(draft);
        Assert.Equal(valid, !result.ContainsKey("Stops[0].ContactName"));
        Assert.Equal(valid, !result.ContainsKey("CargoLots[0].CargoName"));
        Assert.Equal(key, lot.PickupStopKey); Assert.Equal(name.Trim(), stop.ContactName);
    }
}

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
