using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Logistics.Contracts.Quotations;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationReplyContractTests
{
    [Theory]
    [InlineData("ACCEPTED", null, true)]
    [InlineData("REJECTED", null, false)]
    [InlineData("REJECTED", "   ", false)]
    [InlineData("REVISION_REQUESTED", "", false)]
    [InlineData("REVISION_REQUESTED", "  Cần sửa giá  ", true)]
    [InlineData("REJECTED", "Không đồng ý", true)]
    [InlineData("INVALID", "Reason", false)]
    public void Decision_and_reason_follow_agreed_rules(string decision, string? comment, bool expected)
    {
        var input = new QuotationReplyRequest { Decision = decision, Comment = comment };
        Assert.Equal(expected, Validator.TryValidateObject(input, new(input), [], true));
        Assert.Equal(string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), input.Comment);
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
