using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact]
    public Task AiProposalEditorPreservesMissingRowsIdentityReceiptsAndTimestampPrecision() => OnStaAsync(async () =>
    {
        var requests = new Requests();
        var vm = new TransportRequestEditorViewModel(requests, new Customers());
        var pickup = Guid.NewGuid(); var delivery = Guid.NewGuid(); var lot = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow.AddDays(30).AddTicks(1234);
        await vm.InitializeProposalAsync(new() { CustomerId = 1, RequestedPickupAt = time,
            Stops = [new() { ClientKey = pickup, StopType = "PICKUP", SequenceNumber = 1, Address = "Địa chỉ lấy fixture",
                ContactName = "Fixture", ContactPhone = "0901234567", Latitude = 10.77m, Longitude = 106.69m, LocationConfirmationToken = "fixture-receipt" },
                new() { ClientKey = delivery, StopType = "DELIVERY", SequenceNumber = 2, Address = "Địa chỉ giao fixture" }],
            CargoLots = [new() { ClientKey = lot, CargoName = "Hàng còn thiếu kg", Unit = "Thùng", Quantity = 2,
                PickupStopKey = pickup, DeliveryStopKey = delivery }] }, CancellationToken.None);
        var captured = vm.CaptureProposal(); Assert.NotNull(captured); Assert.Equal(time.ToUniversalTime(), captured.RequestedPickupAt);
        Assert.Equal(new[] { pickup, delivery }, captured.Stops.Select(s => s.ClientKey));
        Assert.Equal("fixture-receipt", captured.Stops[0].LocationConfirmationToken);
        var cargo = Assert.Single(captured.CargoLots); Assert.Equal(lot, cargo.ClientKey); Assert.Null(cargo.WeightKg);
        Assert.Equal(pickup, cargo.PickupStopKey); Assert.Equal(delivery, cargo.DeliveryStopKey); Assert.Equal(0, requests.Calls);
        vm.CargoLots[0].WeightKgText = "không phải số";
        Assert.Null(vm.CaptureProposal()); Assert.Equal("không phải số", vm.CargoLots[0].WeightKgText); Assert.Equal(0, requests.Calls);
    });
}
