using Logistics.Application.Quotations;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationNumberTests
{
    [Theory]
    [InlineData(1L, "QUO-000001")]
    [InlineData(999999L, "QUO-999999")]
    [InlineData(1000000L, "QUO-1000000")]
    public void Formats_reserved_server_identity_without_truncation(long id, string expected)
        => Assert.Equal(expected, QuotationNumber.Format(id));
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Invalid_identity_is_rejected(long id)
        => Assert.Throws<ArgumentOutOfRangeException>(() => QuotationNumber.Format(id));
}
