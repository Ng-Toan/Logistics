using System.Text.Json;
using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.TransportRequests;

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
