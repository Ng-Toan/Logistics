using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationValidityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(-5)]
    public void Default_is_exactly_168_hours_from_server_creation(int offset)
    {
        var created = new DateTimeOffset(2030, 12, 28, 23, 59, 38, TimeSpan.FromHours(offset));
        var expiry = QuotationValidity.AtCreation(created, null);
        Assert.Equal(TimeSpan.FromHours(168), expiry - created);
        Assert.Equal(created.AddHours(168), expiry);
    }
    [Fact]
    public void Admin_selected_expiry_is_preserved_exactly()
    {
        var created = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var selected = created.AddHours(11).AddSeconds(9);
        Assert.Equal(selected, QuotationValidity.AtCreation(created, selected));
    }
    [Fact]
    public void Only_creation_accepts_missing_expiry_as_server_default()
    {
        Assert.Empty(QuotationDraftValidator.Validate(new CreateQuotationDraftRequest { RequestId = 1 }));
        Assert.Contains("ValidUntil", QuotationDraftValidator.Validate(new UpdateQuotationDraftRequest { RequestId = 1, RowVersion = 0 }).Keys);
    }
}
