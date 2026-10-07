using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Logistics.Contracts.Customers;
using Logistics.Infrastructure.Customers;

namespace Logistics.UnitTests.Customers;

public sealed class CustomerContractTests
{
    [Theory]
    [InlineData("INDIVIDUAL", null, true)]
    [InlineData("INDIVIDUAL", "0123456789", false)]
    [InlineData("BUSINESS", "0123456789", true)]
    [InlineData("BUSINESS", "0123456789012", true)]
    [InlineData("BUSINESS", null, false)]
    [InlineData("BUSINESS", "abc", false)]
    [InlineData("OTHER", null, false)]
    public void Create_ValidatesCustomerTypeAndTaxCode(string type, string? taxCode, bool expected)
    {
        Assert.Equal(expected, IsValid(new CreateCustomerRequest
        {
            CustomerName = "Customer test", CustomerType = type, TaxCode = taxCode,
            Phone = "0901234567", Email = "customer@example.invalid"
        }));
    }

    [Theory]
    [InlineData(" ", "0901234567", "a@example.invalid")]
    [InlineData("A", "0901234567", "a@example.invalid")]
    [InlineData("Customer", "123", "a@example.invalid")]
    [InlineData("Customer", "0901234567", "invalid-email")]
    public void Create_RejectsInvalidNamePhoneOrEmail(string name, string phone, string email) =>
        Assert.False(IsValid(new CreateCustomerRequest
        {
            CustomerName = name, CustomerType = "INDIVIDUAL", Phone = phone, Email = email
        }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void Update_AcceptsBothActivityStatesAndOmittedState(bool? active) =>
        Assert.True(IsValid(Update(active, 0)));

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public void Update_RequiresNonnegativeRowVersion(long? version) =>
        Assert.False(IsValid(Update(true, version)));

    [Theory]
    [InlineData("ACCEPT", true)]
    [InlineData("REJECT", true)]
    [InlineData("OTHER", false)]
    public void Verification_ValidatesDecision(string decision, bool expected) =>
        Assert.Equal(expected, IsValid(new CustomerEmailVerificationDecisionRequest
        {
            Token = new string('A', 43), Decision = decision
        }));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    public void Verification_RejectsMalformedToken(string token) =>
        Assert.False(IsValid(new CustomerEmailVerificationDecisionRequest { Token = token, Decision = "ACCEPT" }));

    [Fact]
    public void Token_IsUrlSafeRandom_AndStoredHashMatchesSha256()
    {
        var generator = new CustomerVerificationTokenGenerator();
        var first = generator.Generate();
        var second = generator.Generate();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", first.Token);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first.Token))), first.TokenHash);
        Assert.Equal(first.TokenHash, generator.ComputeHash(first.Token));
        Assert.NotEqual(first.Token, first.TokenHash);
    }

    private static UpdateCustomerRequest Update(bool? active, long? version) => new()
    {
        CustomerName = "Customer test", CustomerType = "INDIVIDUAL", Phone = "0901234567",
        Email = "customer@example.invalid", IsActive = active, RowVersion = version
    };

    private static bool IsValid(object value) => Validator.TryValidateObject(
        value, new ValidationContext(value), new List<ValidationResult>(), validateAllProperties: true);
}
