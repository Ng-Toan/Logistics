using Logistics.Contracts.Contracts;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractTermsInputValidationTests
{
 [Theory]
 [InlineData("CustomerAddress",5,1000)] [InlineData("IssuerAddress",5,1000)]
 [InlineData("CustomerRepresentative",2,250)] [InlineData("IssuerRepresentative",2,250)]
 [InlineData("CustomerTitle",2,150)] [InlineData("IssuerTitle",2,150)]
 [InlineData("IssuerName",2,250)] [InlineData("LegalTerms",20,20000)] [InlineData("Notes",2,4000)]
 public void Text_fields_validate_trimmed_length_and_letters_without_changing_input(string field,int min,int max)
 {
  var property=typeof(ContractTermsInput).GetProperty(field)!;
  var terms=new ContractTermsInput();var key="Terms."+field;
  foreach(var text in new[]{new string('1',min),new string('!',min),new string('Á',min-1),new string('Á',max+1)})
  {
   property.SetValue(terms,text);
   Assert.Contains(key,ContractTermsValidation.Validate(terms).Keys);
   Assert.Equal(text,property.GetValue(terms));
  }
  foreach(var text in new[]{new string('Á',min),new string('Đ',max),"  "+new string('Á',min)+"  ","A"+new string('1',min-1)})
  {
   property.SetValue(terms,text);Assert.DoesNotContain(key,ContractTermsValidation.Validate(terms).Keys);
  }
 }
 [Theory]
 [InlineData("1234567890",true,"1234567890")]
 [InlineData("1234567890001",true,"1234567890001")]
 [InlineData(" 1234567890-001 ",true,"1234567890001")]
 [InlineData("123123",false,"123123")]
 [InlineData("12345678901",false,"12345678901")]
 [InlineData("123456789012",false,"123456789012")]
 [InlineData("１２３４５６７８９０",false,"１２３４５６７８９０")]
 [InlineData("12345-67890001",false,"12345-67890001")]
 [InlineData("1234567890-00A",false,"1234567890-00A")]
 public void Tax_code_checks_structure_and_only_normalizes_valid_branch_format(string input,bool valid,string normalized)
 {
  var terms=new ContractTermsInput{IssuerTaxCode=input};
  Assert.Equal(valid,!ContractTermsValidation.Validate(terms).ContainsKey("Terms.IssuerTaxCode"));
  Assert.Equal(normalized,ContractTermsValidation.Normalize(terms).IssuerTaxCode);
  Assert.Equal(input,terms.IssuerTaxCode);
 }
 [Theory]
 [InlineData("0301234567",true,"0301234567")]
 [InlineData("0591234567",true,"0591234567")]
 [InlineData("0701234567",true,"0701234567")]
 [InlineData("0801234567",true,"0801234567")]
 [InlineData("0901234567",true,"0901234567")]
 [InlineData(" +84901234567 ",true,"0901234567")]
 [InlineData("02438221234",true,"02438221234")]
 [InlineData("+842838221234",true,"02838221234")]
 [InlineData("123123",false,"123123")]
 [InlineData("0401234567",false,"0401234567")]
 [InlineData("0601234567",false,"0601234567")]
 [InlineData("09012345678",false,"09012345678")]
 [InlineData("+840901234567",false,"00901234567")]
 [InlineData("+44901234567",false,"+44901234567")]
 [InlineData("02418221234",false,"02418221234")]
 [InlineData("０９０１２３４５６７",false,"０９０１２３４５６７")]
 public void Phone_supports_vietnam_mobile_landline_and_country_prefix(string input,bool valid,string normalized)
 {
  var terms=new ContractTermsInput{IssuerPhone=input};
  Assert.Equal(valid,!ContractTermsValidation.Validate(terms).ContainsKey("Terms.IssuerPhone"));
  Assert.Equal(normalized,ContractTermsValidation.Normalize(terms).IssuerPhone);
  Assert.Equal(input,terms.IssuerPhone);
 }
 [Fact]public void Incomplete_draft_is_allowed_and_export_still_requires_legal_content()
 {
  Assert.Empty(ContractTermsValidation.Validate(new()));
  var errors=ContractTermsValidation.Validate(new(),true,"BUSINESS");
  foreach(var field in new[]{"CustomerAddress","CustomerRepresentative","CustomerTitle","IssuerName","IssuerAddress","IssuerTaxCode","IssuerRepresentative","LegalTerms"})
   Assert.Contains("Terms."+field,errors.Keys);
  Assert.DoesNotContain("Terms.LegalTermsVersion",errors.Keys);
  Assert.DoesNotContain("Terms.Notes",errors.Keys);
  Assert.Null(ContractTermsValidation.PhoneError(""));
 }
 [Fact]public void Letters_with_digits_and_multiline_terms_are_valid()
 {
  var terms=new ContractTermsInput{IssuerName="3M",IssuerRepresentative="Nguyễn An",IssuerTitle="Giám đốc",CustomerAddress="25 Nguyễn Huệ, Quận 1",LegalTerms="Điều 1: giao 20 kiện hàng.\nĐiều 2: xác nhận giao hàng.",Notes="Giao 2 đợt."};
  Assert.Empty(ContractTermsValidation.Validate(terms));
 }
}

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
