using Logistics.Application.Common.Exceptions;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.RegularCustomers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.RegularCustomers;

public sealed class FrameworkAgreementAndTemplateRuleTests
{
    [Fact]
    public void Half_open_validity_window_is_inclusive_at_start_and_expired_at_end()
    {
        var from = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var to = DateTimeOffset.Parse("2030-02-01T00:00:00Z");

        Assert.False(FrameworkAgreementRules.IsCurrentlyValid(FrameworkAgreementStatus.Active, from, to, from.AddTicks(-1)));
        Assert.True(FrameworkAgreementRules.IsCurrentlyValid(FrameworkAgreementStatus.Active, from, to, from));
        Assert.True(FrameworkAgreementRules.IsCurrentlyValid(FrameworkAgreementStatus.Active, from, to, to.AddTicks(-1)));
        Assert.False(FrameworkAgreementRules.IsCurrentlyValid(FrameworkAgreementStatus.Active, from, to, to));
        Assert.False(FrameworkAgreementRules.IsCurrentlyValid(FrameworkAgreementStatus.Suspended, from, to, from.AddHours(1)));
    }

    [Fact]
    public void Effective_status_and_lifecycle_predicates_match_contract()
    {
        var from = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var to = DateTimeOffset.Parse("2030-02-01T00:00:00Z");

        Assert.Equal(FrameworkAgreementStatus.Draft, FrameworkAgreementRules.ComputeEffectiveStatus(FrameworkAgreementStatus.Draft, to, to.AddDays(5)));
        Assert.Equal(FrameworkAgreementStatus.Terminated, FrameworkAgreementRules.ComputeEffectiveStatus(FrameworkAgreementStatus.Terminated, to, to.AddDays(5)));
        Assert.Equal(FrameworkAgreementStatus.Expired, FrameworkAgreementRules.ComputeEffectiveStatus(FrameworkAgreementStatus.Active, to, to));
        Assert.Equal(FrameworkAgreementStatus.Expired, FrameworkAgreementRules.ComputeEffectiveStatus(FrameworkAgreementStatus.Suspended, to, to.AddMinutes(1)));
        Assert.Equal(FrameworkAgreementStatus.Active, FrameworkAgreementRules.ComputeEffectiveStatus(FrameworkAgreementStatus.Active, to, to.AddTicks(-1)));

        Assert.True(FrameworkAgreementRules.CanUpdate(FrameworkAgreementStatus.Draft));
        Assert.True(FrameworkAgreementRules.CanUpdate(FrameworkAgreementStatus.Active));
        Assert.True(FrameworkAgreementRules.CanUpdate(FrameworkAgreementStatus.Suspended));
        Assert.False(FrameworkAgreementRules.CanUpdate(FrameworkAgreementStatus.Expired));
        Assert.False(FrameworkAgreementRules.CanUpdate(FrameworkAgreementStatus.Terminated));

        Assert.True(FrameworkAgreementRules.CanActivate(FrameworkAgreementStatus.Draft));
        Assert.False(FrameworkAgreementRules.CanActivate(FrameworkAgreementStatus.Active));
        Assert.True(FrameworkAgreementRules.CanSuspend(FrameworkAgreementStatus.Active));
        Assert.False(FrameworkAgreementRules.CanSuspend(FrameworkAgreementStatus.Draft));
        Assert.True(FrameworkAgreementRules.CanResume(FrameworkAgreementStatus.Suspended));
        Assert.False(FrameworkAgreementRules.CanResume(FrameworkAgreementStatus.Terminated));
        Assert.True(FrameworkAgreementRules.CanTerminate(FrameworkAgreementStatus.Active));
        Assert.True(FrameworkAgreementRules.CanTerminate(FrameworkAgreementStatus.Suspended));
        Assert.False(FrameworkAgreementRules.CanTerminate(FrameworkAgreementStatus.Draft));
        Assert.False(FrameworkAgreementRules.CanMarkExpired(FrameworkAgreementStatus.Active, to, to.AddTicks(-1)));
        Assert.True(FrameworkAgreementRules.CanMarkExpired(FrameworkAgreementStatus.Active, to, to));
        Assert.True(FrameworkAgreementRules.CanMarkExpired(FrameworkAgreementStatus.Suspended, to, to.AddSeconds(1)));
    }

    private static UpsertOrderTemplateRequest ValidTemplate(Guid pickupKey, Guid deliveryKey) => new()
    {
        TemplateName = "Tuyến kho Bình Dương",
        Stops =
        [
            new OrderTemplateStopInput
            {
                ClientKey = pickupKey,
                SequenceNumber = 1,
                StopType = "PICKUP",
                Address = "123 Pickup Street",
                Latitude = 10.77m,
                Longitude = 106.70m,
                LocationConfirmationToken = "tok",
                ContactName = "Người gửi",
                ContactPhone = "0901234567",
                HandlingProvider = "COMPANY"
            },
            new OrderTemplateStopInput
            {
                ClientKey = deliveryKey,
                SequenceNumber = 2,
                StopType = "DELIVERY",
                Address = "456 Delivery Street",
                Latitude = 10.78m,
                Longitude = 106.71m,
                LocationConfirmationToken = "tok",
                ContactName = "Người nhận",
                ContactPhone = "0902345678",
                HandlingProvider = "CUSTOMER"
            }
        ],
        Lots =
        [
            new OrderTemplateLotInput
            {
                PickupStopKey = pickupKey,
                DeliveryStopKey = deliveryKey,
                CargoName = "Thùng carton",
                Unit = "BOX",
                Quantity = 10m,
                WeightKg = 125.5m
            }
        ]
    };

    [Fact]
    public void Order_template_validator_accepts_valid_and_rejects_invalid_structures()
    {
        var p = Guid.NewGuid();
        var d = Guid.NewGuid();
        OrderTemplateValidator.ValidateStructure(ValidTemplate(p, d));

        // Duplicate ClientKey.
        var dupKey = ValidTemplate(p, d);
        var dupKeyReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = [dupKey.Stops[0], new OrderTemplateStopInput { ClientKey = p, SequenceNumber = 2, StopType = "DELIVERY" }],
            Lots = dupKey.Lots
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(dupKeyReq));

        // Duplicate SequenceNumber.
        var dupSeqReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = [dupKey.Stops[0], new OrderTemplateStopInput { ClientKey = d, SequenceNumber = 1, StopType = "DELIVERY" }],
            Lots = dupKey.Lots
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(dupSeqReq));

        // Wrong stop type referenced by lot.
        var wrongTypeReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = dupKey.Stops,
            Lots =
            [
                new OrderTemplateLotInput
                {
                    PickupStopKey = d,
                    DeliveryStopKey = p,
                    CargoName = "Thùng carton",
                    Unit = "BOX",
                    Quantity = 1m,
                    WeightKg = 5m
                }
            ]
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(wrongTypeReq));

        // Same pickup and delivery stop.
        var sameStopReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = dupKey.Stops,
            Lots =
            [
                new OrderTemplateLotInput
                {
                    PickupStopKey = p,
                    DeliveryStopKey = p,
                    CargoName = "Thùng carton",
                    Unit = "BOX",
                    Quantity = 1m,
                    WeightKg = 5m
                }
            ]
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(sameStopReq));

        // Invalid weight precision (> 3 decimals) & zero weight.
        foreach (var badWeight in new[] { 0m, -1m, 1.2345m })
        {
            var badWeightReq = new UpsertOrderTemplateRequest
            {
                TemplateName = dupKey.TemplateName,
                Stops = dupKey.Stops,
                Lots =
                [
                    new OrderTemplateLotInput
                    {
                        PickupStopKey = p,
                        DeliveryStopKey = d,
                        CargoName = "Thùng carton",
                        Unit = "BOX",
                        Quantity = 1m,
                        WeightKg = badWeight
                    }
                ]
            };
            Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(badWeightReq));
        }

        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ParseHandlingProvider("THIRD_PARTY"));

        // Null elements in stop or lot arrays must throw BadRequestException instead of NullReferenceException.
        var nullStopReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = [dupKey.Stops[0], null!],
            Lots = dupKey.Lots
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(nullStopReq));

        var nullLotReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops = dupKey.Stops,
            Lots = [null!]
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(nullLotReq));

        // Manual stop address longer than 500 chars must be rejected.
        var longAddrReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops =
            [
                new OrderTemplateStopInput
                {
                    ClientKey = p,
                    SequenceNumber = 1,
                    StopType = "PICKUP",
                    Address = new string('A', 501),
                    Latitude = 10.77m,
                    Longitude = 106.70m,
                    LocationConfirmationToken = "tok",
                    ContactName = "Người gửi",
                    ContactPhone = "0901234567",
                    HandlingProvider = "COMPANY"
                },
                dupKey.Stops[1]
            ],
            Lots = dupKey.Lots
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(longAddrReq));

        // Delivery stop placed before pickup stop must be rejected.
        var reversedStopsReq = new UpsertOrderTemplateRequest
        {
            TemplateName = dupKey.TemplateName,
            Stops =
            [
                new OrderTemplateStopInput
                {
                    ClientKey = d,
                    SequenceNumber = 1,
                    StopType = "DELIVERY",
                    Address = "456 Delivery Street",
                    Latitude = 10.78m,
                    Longitude = 106.71m,
                    LocationConfirmationToken = "tok",
                    ContactName = "Người nhận",
                    ContactPhone = "0902345678",
                    HandlingProvider = "CUSTOMER"
                },
                new OrderTemplateStopInput
                {
                    ClientKey = p,
                    SequenceNumber = 2,
                    StopType = "PICKUP",
                    Address = "123 Pickup Street",
                    Latitude = 10.77m,
                    Longitude = 106.70m,
                    LocationConfirmationToken = "tok",
                    ContactName = "Người gửi",
                    ContactPhone = "0901234567",
                    HandlingProvider = "COMPANY"
                }
            ],
            Lots = dupKey.Lots
        };
        Assert.Throws<BadRequestException>(() => OrderTemplateValidator.ValidateStructure(reversedStopsReq));
    }

    [Fact]
    public void Log40_contracts_and_template_entities_are_strictly_weight_only()
    {
        var types = new[]
        {
            typeof(CustomerOrderTemplate),
            typeof(CustomerOrderTemplateStop),
            typeof(CustomerOrderTemplateLot),
            typeof(CustomerSavedAddress),
            typeof(CustomerFrameworkAgreement),
            typeof(OrderTemplateSummaryResponse),
            typeof(OrderTemplateDetailResponse),
            typeof(OrderTemplateStopResponse),
            typeof(OrderTemplateLotResponse),
            typeof(OrderTemplateStopInput),
            typeof(OrderTemplateLotInput),
            typeof(UpsertOrderTemplateRequest),
            typeof(SavedAddressResponse),
            typeof(UpsertSavedAddressRequest),
            typeof(FrameworkAgreementResponse)
        };

        foreach (var type in types)
        {
            Assert.DoesNotContain(
                type.GetProperties(),
                p => p.Name.Contains("Volume", StringComparison.OrdinalIgnoreCase));
        }
    }
}
