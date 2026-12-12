using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Customers;
namespace Logistics.UnitTests.Customers;
public sealed class CustomerPhoneRulesTests
{
 [Theory][InlineData(null)][InlineData("")][InlineData(" ")][InlineData("+85901234567")][InlineData("+840901234567")][InlineData("84+901234567")][InlineData("090123456")][InlineData("09012345678")][InlineData("1901234567")][InlineData("0９01234567")][InlineData("abcdefghij")]
 public void Create_rejects_invalid_phone_and_does_not_coerce(string? phone)
 {
  var input=new CreateCustomerRequest{CustomerName="Test customer",CustomerType="INDIVIDUAL",Phone=phone!,Email="tester@gmail.com"};
  var errors=new List<ValidationResult>();Assert.False(Validator.TryValidateObject(input,new(input),errors,true));
  Assert.Contains(errors,e=>e.MemberNames.Contains("Phone"));Assert.Equal(phone,input.Phone);
 }
 [Theory][InlineData("0909998888")][InlineData(" 0909998888 ")][InlineData("+84909998888")][InlineData("090 999 8888")]
 public void Exact_ascii_or_trimmed_phone_is_valid(string phone)=>Assert.Null(CustomerValidation.PhoneError(phone));
 [Fact]public void Legacy_update_dto_does_not_validate_format_before_server_can_compare_stored_value()
 {
  var input=new UpdateCustomerRequest{CustomerName="Test customer",CustomerType="INDIVIDUAL",Phone="+84901234567",Email="tester@gmail.com",RowVersion=1};
  Assert.True(Validator.TryValidateObject(input,new(input),[],true));
  Assert.False(CustomerValidation.PhoneChanged(input.Phone,input.Phone));Assert.True(CustomerValidation.PhoneChanged(input.Phone,"0909998888"));
 }
}
