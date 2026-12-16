using Logistics.Contracts.TransportRequests;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Logistics.UnitTests.TransportRequests;

public sealed class InputBoundaryTests
{
    [Fact]
    public void LegacyVolumesCannotOverflowBusinessTotals()
    {
        var lots = new[] { Lot(volume: decimal.MaxValue), Lot(volume: decimal.MaxValue) };
        Assert.Equal(4m, Logistics.Infrastructure.TransportRequests.TransportRequestWriteService.CalculateTotalWeight(lots));
    }
    private static List<ValidationResult> Validate(object input)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(input, new(input), errors, true); return errors;
    }
    private static CargoLotInput Lot(string name = "Hàng", string unit = "kiện", decimal? volume = null, decimal? declared = null) => new()
    { CargoName = name, Unit = unit, Quantity = 1.25m, WeightKg = 2m, PickupStopKey = Guid.NewGuid(), DeliveryStopKey = Guid.NewGuid(), VolumeM3 = volume, DeclaredValue = declared };

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("   ")]
    public void RequiredCargoName_RejectsEmptyAndWhitespace(string? name) => Assert.NotEmpty(Validate(Lot(name!)));
    [Fact] public void CargoLength_IsCheckedAfterTrim()
    {
        Assert.Empty(Validate(Lot("  " + new string('A', 200) + "  ", new string('U', 30))));
        Assert.NotEmpty(Validate(Lot(new string('A', 201))));
        Assert.NotEmpty(Validate(Lot(unit: new string('U', 31))));
    }
    [Fact] public void FractionalQuantity_AndBlankOptionalFields_AreAllowedBySchema() => Assert.Empty(Validate(Lot()));
    [Fact] public void LegacyVolumeIsIgnored_AndDeclaredZeroIsAllowed()
    {
        foreach (var volume in new[] { 0m, -1m, 1.123456m, decimal.MaxValue }) Assert.Empty(Validate(Lot(volume: volume)));
        Assert.Empty(Validate(Lot(declared: 0m)));
        Assert.NotEmpty(Validate(Lot(declared: -1m)));
        Assert.NotEmpty(Validate(Lot(declared: 1.001m)));
        Assert.NotEmpty(Validate(Lot(declared: 10000000000000000m)));
    }
    private static RequestStopInput Stop(string phone = "0901234567", string name = "Liên hệ",
        decimal lat = 90m, decimal lon = 180m, DateTimeOffset? start = null, DateTimeOffset? end = null) => new()
    { ClientKey = Guid.NewGuid(), StopType = "PICKUP", SequenceNumber = 1, ContactName = name, ContactPhone = phone,
      Address = "Địa chỉ thử", Latitude = lat, Longitude = lon, WindowStartAt = start, WindowEndAt = end };
    [Fact] public void PhoneAndContactName_UseRequestVietnamFormatAndSqlNameBoundaryAfterTrim()
    {
        Assert.Empty(Validate(Stop(" +84 28 3822 1234 ", " " + new string('A', 150) + " ")));
        Assert.NotEmpty(Validate(Stop("+123456789012345"))); // old international-only shape is no longer the contact policy
        Assert.NotEmpty(Validate(Stop("12345678")));
        Assert.NotEmpty(Validate(Stop("1234567890123456")));
        Assert.NotEmpty(Validate(Stop(name: new string('A', 151))));
        Assert.NotEmpty(Validate(Stop(name: "   ")));
    }
    [Fact] public void CoordinateBoundsRejectInvalidValuesButLegacyWindowsAreIgnored()
    {
        Assert.Empty(Validate(Stop()));
        Assert.NotEmpty(Validate(Stop(lat: 90.000001m)));
        Assert.NotEmpty(Validate(Stop(lon: -180.000001m)));
        var at = new DateTimeOffset(2026, 10, 20, 8, 0, 0, TimeSpan.FromHours(7));
        Assert.Empty(Validate(Stop(start: at, end: at)));
        Assert.Empty(Validate(Stop(start: at, end: at.AddMinutes(-1))));
        Assert.Empty(Validate(Stop(start: at, end: at.AddMinutes(1))));
    }
}

public sealed class ExactDecimalInputTests
{
    [Theory]
    [InlineData("1.0000000000000000000000000000000000001")]
    [InlineData("90.000000000000000000000000000000000001")]
    public void Precision_IsCheckedBeforeNativeDecimalCanRound(string text)
    {
        Assert.False(ExactDecimalInput.TryParse(text, 6, out _));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RequestStopInput>("{\"Latitude\":" + text + "}"));
    }
    [Theory] [InlineData("1.234", "1.234")] [InlineData("1.2340", "1.234")]
    [InlineData("1234e-3", "1.234")] [InlineData("1000e-4", "0.1")]
    public void ExactJsonValues_TrailingZerosAndExponents_ArePreserved(string text, string expected)
    {
        var input = JsonSerializer.Deserialize<CargoLotInput>("{\"WeightKg\":" + text + "}")!;
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), input.WeightKg);
    }
    [Fact] public void OptionalNull_IsNotConvertedToZero()
    {
        var input = JsonSerializer.Deserialize<CargoLotInput>("{\"VolumeM3\":null,\"DeclaredValue\":0}")!;
        Assert.Null(input.VolumeM3); Assert.Equal(0, input.DeclaredValue);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CargoLotInput>("{\"DeclaredValue\":1.001}"));
    }
    [Fact] public void CargoCorrelationKeys_CannotBeEmptyOrDuplicated()
    {
        var key = Guid.NewGuid();
        var input = new CreateTransportRequestDraftRequest { CustomerId = 1,
            CargoLots = [new() { ClientKey = key }, new() { ClientKey = key }] };
        Assert.Contains("CargoLots", Logistics.Application.TransportRequests.TransportRequestDraftValidator.Validate(input).Keys);
    }
}
