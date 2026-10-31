using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Quotations;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationReplyTokenTests
{
    [Fact]
    public void Generated_capability_is_random_scoped_and_roundtrips_without_changing_log20_hash()
    {
        var first = QuotationReplyToken.Create(); var second = QuotationReplyToken.Create();
        Assert.Matches(@"\A[A-Za-z0-9_-]{43}\z", first.Token);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(first.Hash, QuotationReplyToken.Hash(first.Token));
        Assert.Equal(64, first.Hash.Length);
        Assert.NotEqual(new CustomerVerificationTokenGenerator().ComputeHash(first.Token), first.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    public void Invalid_token_is_rejected_before_database_lookup(string? token)
        => Assert.Null(QuotationReplyToken.Hash(token));
}
