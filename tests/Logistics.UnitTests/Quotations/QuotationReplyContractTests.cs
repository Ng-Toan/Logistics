using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Logistics.Contracts.Quotations;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationReplyContractTests
{
    [Theory]
    [InlineData("ACCEPTED", null, true)]
    [InlineData("ACCEPTED", " \t\n", true)]
    [InlineData("REJECTED", null, false)]
    [InlineData("REJECTED", "   ", false)]
    [InlineData("REVISION_REQUESTED", "", false)]
    [InlineData("REVISION_REQUESTED", "  Cần sửa giá  ", true)]
    [InlineData("REJECTED", "Không đồng ý", true)]
    [InlineData("ACCEPTED", "123456", false)]
    [InlineData("REJECTED", "123456", false)]
    [InlineData("REVISION_REQUESTED", "123456", false)]
    [InlineData("REJECTED", "١٢٣٤٥٦", false)]
    [InlineData("REJECTED", "--- !!!", false)]
    [InlineData("REVISION_REQUESTED", "😀😀", false)]
    [InlineData("REJECTED", "Sai giá 10%", true)]
    [InlineData("ACCEPTED", "Đồng ý giá 1000", false)]
    [InlineData("ACCEPTED", "Cần\nsửa giá", false)]
    [InlineData("REVISION_REQUESTED", "Cần sửa\nphí bốc xếp", true)]
    [InlineData("REVISION_REQUESTED", "\U00010400", true)]
    [InlineData("INVALID", "Reason", false)]
    public void Decision_and_reason_follow_agreed_rules(string decision, string? comment, bool expected)
    {
        var input = new QuotationReplyRequest { Decision = decision, Comment = comment };
        Assert.Equal(expected, Validator.TryValidateObject(input, new(input), [], true));
        Assert.Equal(string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), input.Comment);
    }
    [Fact]
    public void Long_multiline_reason_remains_valid_without_an_unrequested_length_limit()
    {
        var comment="Lý do\n"+new string('Á',5000);
        var input=new QuotationReplyRequest{Decision="REVISION_REQUESTED",Comment=comment};
        Assert.True(Validator.TryValidateObject(input,new(input),[],true));Assert.Equal(comment,input.Comment);
    }
    [Fact]
    public void Client_cannot_supply_responded_email_or_server_state_in_reply_body()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<QuotationReplyRequest>(
            "{\"decision\":\"ACCEPTED\",\"respondedEmail\":\"attacker@example.invalid\"}", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<QuotationReplyRequest>(
            "{\"decision\":\"ACCEPTED\",\"quotationId\":99}", options));
    }
}
