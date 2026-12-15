using System.ComponentModel.DataAnnotations;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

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
