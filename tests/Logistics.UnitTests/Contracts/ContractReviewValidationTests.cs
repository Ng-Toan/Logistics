using Logistics.Contracts.Contracts;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractReviewValidationTests
{
 [Theory][InlineData(null,false)][InlineData("",false)][InlineData(" \t\n",false)]
 [InlineData("123123",false)][InlineData("١٢٣٤٥",false)][InlineData("--- !!!",false)][InlineData("😀😀",false)]
 [InlineData("Á",true)][InlineData("  Bổ sung địa chỉ 25  ",true)][InlineData("Thiếu\nđiều khoản",true)]
 public void Return_reason_requires_a_letter(string? reason,bool valid)
  =>Assert.Equal(valid,ContractReviewValidation.ReasonError(reason) is null);
 [Theory][InlineData(4000,true)][InlineData(4001,false)]
 public void Return_reason_preserves_existing_length_limit(int length,bool valid)
  =>Assert.Equal(valid,ContractReviewValidation.ReasonError(new string('Á',length)) is null);
}
