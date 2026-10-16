using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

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
