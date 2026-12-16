using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using System.Text.Json;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractSnapshotValidationTests
{
 private static ContractSnapshotData Valid() => new(1,2,1,1,
  new(3,"Customer","Address",null,"customer@example.invalid","0901234567","INDIVIDUAL"),
  new(null,"Issuer","Address",null,null,null),
  [new(10,"PICKUP",1,"A",10,106),new(20,"DELIVERY",2,"B",11,107)],
  [new(1,"Cargo",10,20,1,"box")], [new("Fee",.125m,800m,100m)],
  new(100m,30,30m,70),"SYNTHETIC TEST TERMS; not production legal content","test-only",new(48,"FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS",true));
 [Fact] public void Verified_structured_fixture_is_ready_without_generating_content()
  => Assert.Empty(ContractSnapshotValidator.Validate(Valid()));
 [Theory] [InlineData(null)] [InlineData("")] [InlineData(" ")]
 public void Terms_version_is_optional_but_legal_content_is_still_required(string? version)
 {
  var snapshot=Valid() with {LegalTermsVersion=version};
  Assert.Empty(ContractSnapshotValidator.Validate(snapshot));
  Assert.Contains("LegalTerms",ContractSnapshotValidator.Validate(snapshot with {ApprovedLegalTerms=" "}).Keys);
  Assert.Equal(version,snapshot.LegalTermsVersion);
 }
 [Fact] public void Reorder_does_not_change_cargo_links_but_wrong_stop_type_is_rejected()
 {
  var v=Valid(); Assert.Empty(ContractSnapshotValidator.Validate(v with { Stops=v.Stops.Reverse().ToArray() }));
  Assert.Contains("CargoLots",ContractSnapshotValidator.Validate(v with { CargoLots=[v.CargoLots[0] with { PickupStopId=20 }] }).Keys);
 }
 [Theory] [InlineData("090123456")] [InlineData("09012345678")] [InlineData("090 234567")] [InlineData("0９01234567")]
 public void Legacy_customer_phone_is_not_revalidated_but_issuer_phone_is(string phone)
 {
  var v=Valid(); Assert.DoesNotContain("Customer.Phone",ContractSnapshotValidator.Validate(v with { Customer=v.Customer with { Phone=phone } }).Keys); Assert.Contains("Issuer.Phone",ContractSnapshotValidator.Validate(v with {Issuer=v.Issuer with {Phone=phone}}).Keys);
 }
 [Fact] public void Phone_validation_trims_edges_without_mutating_source_data()
 {
  var v=Valid(); var input=v with { Customer=v.Customer with { Phone=" 0901234567 " } };
  Assert.Empty(ContractSnapshotValidator.Validate(input));
  Assert.Equal(" 0901234567 ",input.Customer.Phone);
 }
 [Fact] public void Missing_legal_content_and_incorrect_line_amount_block_readiness()
 {
  var v=Valid(); var errors=ContractSnapshotValidator.Validate(v with { ApprovedLegalTerms=null, Charges=[v.Charges[0] with { Amount=101m }] });
  Assert.Contains("LegalTerms",errors.Keys); Assert.Contains("Charges[0].Amount",errors.Keys);
 }
 [Fact] public void Overflow_and_null_nested_values_return_errors()
 {
  var v=Valid(); Assert.NotEmpty(ContractSnapshotValidator.Validate(v with { Charges=[new("Fee",decimal.MaxValue,decimal.MaxValue,0)] }));
  Assert.NotEmpty(ContractSnapshotValidator.Validate(v with { Customer=null!, Stops=[null!],CargoLots=[null!],Amounts=null! }));
 }
}

public sealed class ContractCustomerTypeTests
{
 [Fact]public void Missing_type_deserializes_as_null_not_individual()
 {
  var party=JsonSerializer.Deserialize<SnapshotParty>("{\"CustomerId\":1,\"Name\":\"Legacy\",\"Address\":\"A\"}")!;
  Assert.Null(party.CustomerType);
  var f=ContractOperationsTests.PdfFixture();Assert.Contains("Customer.CustomerType",ContractSnapshotValidator.Validate(f.Snapshot with {Customer=party}).Keys);
 }
 [Fact]public void Individual_self_signs_without_customer_role_tax_or_other_representative()
 {
  var f=ContractOperationsTests.PdfFixture();var terms=f.Terms with {CustomerRepresentative="",CustomerTitle=""};
  Assert.Empty(ContractTermsValidation.Validate(terms,true,"INDIVIDUAL"));Assert.Empty(ContractSnapshotValidator.Validate(f.Snapshot));
 }
 [Fact]public void Business_requires_tax_representative_and_title_at_export_but_draft_can_be_incomplete()
 {
  var f=ContractOperationsTests.PdfFixture();var t=f.Terms with {CustomerRepresentative="",CustomerTitle=""};
  Assert.Empty(ContractTermsValidation.Validate(t,false,"BUSINESS"));
  var errors=ContractTermsValidation.Validate(t,true,"BUSINESS");Assert.Contains("Terms.CustomerRepresentative",errors.Keys);Assert.Contains("Terms.CustomerTitle",errors.Keys);
  Assert.Contains("Customer.TaxCode",ContractSnapshotValidator.Validate(f.Snapshot with {Customer=f.Snapshot.Customer with {CustomerType="BUSINESS"}}).Keys);
  Assert.Empty(ContractSnapshotValidator.Validate(f.Snapshot with {Customer=f.Snapshot.Customer with {CustomerType="BUSINESS",TaxCode="0123456789"}}));
 }
}
