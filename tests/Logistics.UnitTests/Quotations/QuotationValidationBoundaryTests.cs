using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationValidationBoundaryTests
{
 private static QuotationChargeInput Line(decimal? quantity=1,decimal? price=100,string? description="Phí")=>new()
 {ClientKey=Guid.NewGuid(),ChargeType="ADJUSTMENT",Description=description!,Quantity=quantity,UnitPrice=price,SequenceNumber=1};
 private static IReadOnlyDictionary<string,string[]> Check(QuotationChargeInput line)=>QuotationDraftValidator.Validate(new CreateQuotationDraftRequest{RequestId=1,Items=[line]});
 [Theory][InlineData("",false)][InlineData(" \t\r\n",false)][InlineData(null,false)][InlineData(" Phí có dấu ",true)]
 [InlineData("123",false)][InlineData("١٢٣",false)][InlineData("---",false)]
 [InlineData("Phí bốc xếp đợt 2",true)][InlineData("3M",true)][InlineData("Phí\nvận chuyển",true)]
 public void Description_is_required_and_trimmed(string? value,bool valid)
  =>Assert.Equal(valid,!Check(Line(description:value)).ContainsKey("Items[0].Description"));
 [Fact]public void Description_exact_boundary_and_quantity_numeric_boundaries()
 {
  Assert.Empty(Check(Line(description:new string('Á',250))));
  Assert.Contains("Items[0].Description",Check(Line(description:new string('Á',251))).Keys);
  foreach(var value in new decimal?[]{null,0,-1,.0001m,100000000000m,decimal.MaxValue})
   Assert.Contains("Items[0].Quantity",Check(Line(quantity:value)).Keys);
  foreach(var value in new[]{.001m,.125m,99999999999.999m})Assert.Empty(Check(Line(quantity:value,price:0)));
 }
 [Fact]public void Whole_price_exact_boundary_fractional_negative_null_and_overflow()
 {
  foreach(var value in new decimal?[]{null,-1,.01m,10000000000000000m,decimal.MaxValue})
   Assert.Contains("Items[0].UnitPrice",Check(Line(price:value)).Keys);
  Assert.Empty(Check(Line(price:0)));Assert.Empty(Check(Line(price:QuotationMoney.MaximumVnd)));
 }
 [Theory][InlineData(null,false)][InlineData("",false)][InlineData("  ",false)]
 [InlineData(" 0901234567 ",true)][InlineData("0901234567",true)]
 [InlineData("090123456",false)][InlineData("09012345678",false)][InlineData("1901234567",false)]
 [InlineData("090 1234567",false)][InlineData("09012a4567",false)][InlineData("０９０１２３４５６７",false)]
 [InlineData("0٩٠١٢٣٤٥٦٧",false)][InlineData("0901234567\nX",false)]
 public void Required_phone_uses_ascii_digits_and_only_edge_trim(string? raw,bool valid)
  =>Assert.Equal(valid,QuotationValidation.PhoneError(raw,true) is null);
 [Fact]public void Rounding_is_per_line_away_from_zero_and_preserves_source_decimals()
 {
  const decimal quantity=.125m;const decimal price=100m;
  Assert.Equal(13m,QuotationMoney.LineAmount(quantity,price));
  Assert.Equal(100013m,QuotationMoney.LineAmount(1,100000)+QuotationMoney.LineAmount(quantity,price));
  Assert.Equal(2m,QuotationMoney.LineAmount(.005m,100)+QuotationMoney.LineAmount(.005m,100));
  Assert.Equal(.125m,quantity);Assert.Equal(100m,price);
  Assert.Throws<OverflowException>(()=>QuotationMoney.LineAmount(decimal.MaxValue,2));
 }
 [Fact]public void Duplicate_line_identity_sequence_null_and_discount_fail()
 {
  var line=Line();
  foreach(var items in new List<QuotationChargeInput>[] { [line,line], [null!] })
   Assert.Contains("Items",QuotationDraftValidator.Validate(new CreateQuotationDraftRequest{RequestId=1,Items=items}).Keys);
  Assert.Contains("DiscountAmount",QuotationDraftValidator.Validate(new CreateQuotationDraftRequest{RequestId=1,DiscountAmount=1}).Keys);
  Assert.Contains("RequestId",QuotationDraftValidator.Validate(new CreateQuotationDraftRequest{RequestId=0}).Keys);
 }
}
