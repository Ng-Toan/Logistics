using Logistics.Contracts.Staff;

namespace Logistics.UnitTests.Staff;

public sealed class StaffInputValidationTests
{
    [Theory]
    [InlineData("0901234567", "0901234567")]
    [InlineData(" 0987654321 ", "0987654321")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Phone_accepts_valid_ten_digit_vietnam_numbers_or_empty(string? input, string? expected)
    {
        var error = StaffInputValidation.ValidatePhone(input, out var normalized);
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("901234567")]
    [InlineData("09012345678")]
    [InlineData("1234567890")]
    [InlineData("09012abc67")]
    [InlineData("0909 123 456")]
    [InlineData("+84901234567")]
    public void Phone_rejects_invalid_length_prefix_letters_or_spaces(string input)
    {
        var error = StaffInputValidation.ValidatePhone(input, out var normalized);
        Assert.NotNull(error);
        Assert.Null(normalized);
    }

    [Theory]
    [InlineData("hoso.cskh@example.invalid", "hoso.cskh@example.invalid")]
    [InlineData("nv@company.vn", "nv@company.vn")]
    [InlineData("abc@gmail.com", "abc@gmail.com")]
    [InlineData(" abc+tag@utc2.edu.vn ", "abc+tag@utc2.edu.vn")]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    public void Email_accepts_strict_valid_addresses_or_empty(string? input, string? expected)
    {
        var error = StaffInputValidation.ValidateEmail(input, out var normalized);
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("abc@def")]
    [InlineData("abc@.com")]
    [InlineData("abc@def.")]
    [InlineData("a b@c.com")]
    [InlineData("abc..d@x.com")]
    [InlineData("@x.com")]
    [InlineData(".abc@x.com")]
    [InlineData("abc.@x.com")]
    [InlineData("abc@-x.com")]
    [InlineData("abc@x-.com")]
    [InlineData("abc@x.1")]
    [InlineData("abc@x.c")]
    [InlineData("a@@b.com")]
    public void Email_rejects_malformed_or_loose_addresses(string input)
    {
        var error = StaffInputValidation.ValidateEmail(input, out var normalized);
        Assert.NotNull(error);
        Assert.Null(normalized);
    }

    [Theory]
    [InlineData("nv.hoso_01", "nv.hoso_01")]
    [InlineData(" staff-1 ", "staff-1")]
    [InlineData("abc", "abc")]
    public void Username_accepts_valid_ascii_handles(string input, string expected)
    {
        var error = StaffInputValidation.ValidateUsername(input, out var normalized);
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ab")]
    [InlineData("nv ho so")]
    [InlineData("nv@hoso")]
    [InlineData("nv!hoso")]
    [InlineData("nhânviên")]
    public void Username_rejects_short_spaces_diacritics_or_special_chars(string input)
    {
        var error = StaffInputValidation.ValidateUsername(input, out _);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("Nguyễn Văn Hồ Sơ", "Nguyễn Văn Hồ Sơ")]
    [InlineData(" Lê Thị Minh-Châu ", "Lê Thị Minh-Châu")]
    [InlineData("Trần D'An Jr.", "Trần D'An Jr.")]
    [InlineData("Edited 0", "Edited 0")]
    public void FullName_accepts_vietnamese_and_punctuation(string input, string expected)
    {
        var error = StaffInputValidation.ValidateFullName(input, out var normalized);
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345")]
    [InlineData("---...")]
    [InlineData("Nguyễn\nAn")]
    public void FullName_rejects_blank_digits_only_symbols_only_or_control_chars(string input)
    {
        var error = StaffInputValidation.ValidateFullName(input, out _);
        Assert.NotNull(error);
    }

    [Fact]
    public void Optional_department_and_job_title_reject_oversize_or_control_chars()
    {
        Assert.Null(StaffInputValidation.ValidateOptionalText("  Kinh doanh - CSKH  ", "Bộ phận", out var ok));
        Assert.Equal("Kinh doanh - CSKH", ok);
        Assert.NotNull(StaffInputValidation.ValidateOptionalText(new string('a', 151), "Bộ phận", out _));
        Assert.NotNull(StaffInputValidation.ValidateOptionalText("CSKH\tOps", "Chức danh", out _));
    }

    [Theory]
    [InlineData("12345678901")]
    [InlineData("            ")]
    [InlineData(" 123456789012")]
    [InlineData("123456789012 ")]
    [InlineData("123456\n789012")]
    public void TemporaryPassword_rejects_short_blank_control_or_edge_spaces(string input)
    {
        Assert.NotNull(StaffInputValidation.ValidateTemporaryPassword(input));
    }
}
