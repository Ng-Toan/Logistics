using Logistics.Contracts.Authentication;

namespace Logistics.UnitTests.Authentication;

public sealed class DriverPasswordPolicyTests
{
    [Theory]
    [InlineData("Abc123!", false)]
    [InlineData("abc123!x", false)]
    [InlineData("ABC123!X", false)]
    [InlineData("Abcdef!x", false)]
    [InlineData("Abcdef12", false)]
    [InlineData("Abc123!x", true)]
    public void RequiresLengthAndAllCharacterKinds(string password, bool expected) =>
        Assert.Equal(expected, DriverPasswordPolicy.IsValid(password));
}
