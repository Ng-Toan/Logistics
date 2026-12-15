using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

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
