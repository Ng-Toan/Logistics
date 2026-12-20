using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Customers;

namespace Logistics.UnitTests.Customers;

public sealed class CustomerInputValidationTests
{
    [Fact]
    public void NumericAndOneLetterNamesExplainBothRequirementsInTheSameMessage()
    {
        Assert.Equal(CustomerValidation.NameRequirement, CustomerValidation.NameError("123"));
        Assert.Equal(CustomerValidation.NameRequirement, CustomerValidation.NameError("A"));
        Assert.Null(CustomerValidation.NameError("A1"));
    }
    [Theory]
    [InlineData(null, false)] [InlineData("", false)] [InlineData("   ", false)] [InlineData("123", false)]
    [InlineData("+ - 123", false)] [InlineData("A", false)] [InlineData("Tuấn Anh", true)]
    [InlineData("Công ty 123", true)] [InlineData("A1", true)] [InlineData("  Tess  ", true)]
    public void NamesRequireALetterAndRespectExistingLength(string? value, bool valid) =>
        Assert.Equal(valid, CustomerValidation.NameError(value) == null);

    [Theory]
    [InlineData("contact@company.vn", true)] [InlineData("a@gmail.com", false)] [InlineData("abcd@gmail.com", false)] [InlineData("abc12@gmail.com", true)]
    [InlineData("123@gmail.com", false)] [InlineData(" abcde@company.vn ", true)]
    [InlineData("12345@gmail.com", true)] [InlineData("abcd.e@gmail.com", true)] [InlineData("ABCDE1@gmail.com", true)]
    [InlineData("abcde@gmail.com", true)] [InlineData("khachhang+test@gmail.com", true)] [InlineData("abcde", false)]
    [InlineData("abcde@GMAIL.COM", true)] [InlineData("abcde@outlook.com", true)] [InlineData("abcde@gmail.com.evil", true)]
    [InlineData("abcde@gmial.com", true)] [InlineData("a_bcd@gmail.com", true)] [InlineData("a..b@gmail.com", false)]
    [InlineData(".abc@gmail.com", false)] [InlineData("abc.@gmail.com", false)] [InlineData("a b@gmail.com", false)]
    [InlineData("abcde@@gmail.com", false)] [InlineData(null, false)] [InlineData("", false)] [InlineData(" ", false)]
    public void EmailChecksSyntaxWithoutProviderAllowlist(string? value, bool valid) =>
        Assert.Equal(valid, CustomerValidation.EmailError(value) == null);

    [Theory]
    [InlineData("0301234567", true)] [InlineData("0501234567", true)] [InlineData("0701234567", true)]
    [InlineData("0801234567", true)] [InlineData("0901234567", true)] [InlineData(" 0901234567 ", true)]
    [InlineData("0000000000", false)] [InlineData("0101234567", false)] [InlineData("0201234567", false)]
    [InlineData("0401234567", false)] [InlineData("0601234567", false)] [InlineData("+84901234567", true)]
    [InlineData("+84 901 234 567", true)] [InlineData("090-1234567", true)] [InlineData("+840901234567", false)]
    [InlineData("84+901234567", false)] [InlineData("+85901234567", false)]
    [InlineData("090１２３4567", false)] [InlineData("0901234567\n1", false)] [InlineData("090123456", false)]
    [InlineData("090 999 8888", true)] [InlineData("09012345678", false)] [InlineData("1901234567", false)]
    [InlineData("abcdefghij", false)] [InlineData(null, false)] [InlineData("", false)] [InlineData(" ", false)]
    public void PhoneChecksVietnamMobilePrefixWithoutCoercingInput(string? value, bool valid) =>
        Assert.Equal(valid, CustomerValidation.PhoneError(value) == null);

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData(" ")] [InlineData("+85901234567")]
    [InlineData("+840901234567")] [InlineData("090123456")] [InlineData("0９01234567")] [InlineData("abcdefghij")]
    public void CreateDtoRejectsInvalidPhoneWithoutCoercing(string? phone)
    {
        var input = new CreateCustomerRequest { CustomerName = "Test customer", CustomerType = "INDIVIDUAL", Phone = phone!, Email = "tester@gmail.com" };
        var errors = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(input, new(input), errors, true));
        Assert.Contains(errors, e => e.MemberNames.Contains("Phone"));
        Assert.Equal(phone, input.Phone);
    }

    [Fact]
    public void LegacyUpdateDtoDefersPhoneFormatCheckUntilServerComparesStoredValue()
    {
        var input = new UpdateCustomerRequest { CustomerName = "Test customer", CustomerType = "INDIVIDUAL", Phone = "+84901234567", Email = "tester@gmail.com", RowVersion = 1 };
        Assert.True(Validator.TryValidateObject(input, new(input), [], true));
        Assert.False(CustomerValidation.PhoneChanged(input.Phone, input.Phone));
        Assert.True(CustomerValidation.PhoneChanged(input.Phone, "0909998888"));
    }

    [Theory]
    [InlineData("+84901234567", "0901234567")]
    [InlineData("+84 901 234 567", "0901234567")]
    [InlineData("(090) 123.4567", "0901234567")]
    [InlineData(" 0901234567 ", "0901234567")]
    public void AcceptedPhoneFormatsHaveOneCanonicalStorageRepresentation(string input, string expected)
    {
        Assert.Null(CustomerValidation.PhoneError(input)); Assert.Equal(expected, CustomerValidation.NormalizePhone(input));
        var request = new CreateCustomerRequest { CustomerName = "Test customer", CustomerType = "INDIVIDUAL", Phone = input, Email = "abcde@gmail.com" };
        Assert.True(Validator.TryValidateObject(request, new(request), [], true)); Assert.Equal(input, request.Phone);
    }

    [Theory]
    [InlineData("BUSINESS", null, false)] [InlineData("BUSINESS", "1234567890", true)]
    [InlineData("BUSINESS", "1234567890123", true)] [InlineData("BUSINESS", "123456789012", false)]
    [InlineData("BUSINESS", "abcd567890", false)] [InlineData("INDIVIDUAL", null, true)]
    [InlineData("INDIVIDUAL", "1234567890", false)]
    public void TaxCodeRetainsExistingBusinessRule(string type, string? value, bool valid) =>
        Assert.Equal(valid, CustomerValidation.TaxCodeError(type, value) == null);

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void BothDtosRejectNumericNamesAndInvalidEmailAndUseVietnameseRequiredMessages(bool update)
    {
        object bad = update ? new UpdateCustomerRequest { CustomerName = "123", CustomerType = "INDIVIDUAL", Phone = "0901234567", Email = "a@@outlook.com", RowVersion = 1 }
            : new CreateCustomerRequest { CustomerName = "123", CustomerType = "INDIVIDUAL", Phone = "0901234567", Email = "a@@outlook.com" };
        var errors = new List<ValidationResult>(); Assert.False(Validator.TryValidateObject(bad, new(bad), errors, true));
        Assert.Contains(errors, e => e.MemberNames.Contains("CustomerName")); Assert.Contains(errors, e => e.MemberNames.Contains("Email"));
        object empty = update ? new UpdateCustomerRequest { CustomerName = "Khách hàng", CustomerType = "INDIVIDUAL", Phone = "0901234567", Email = "", RowVersion = 1 }
            : new CreateCustomerRequest { CustomerName = "Khách hàng", CustomerType = "INDIVIDUAL", Phone = "0901234567", Email = "" };
        errors.Clear(); Assert.False(Validator.TryValidateObject(empty, new(empty), errors, true));
        Assert.Contains(errors, e => e.ErrorMessage == "Vui lòng nhập email khách hàng.");
    }
}
