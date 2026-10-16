using Logistics.Infrastructure.Authentication;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.TransportRequests;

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
