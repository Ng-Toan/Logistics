using System.Text.Json;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
namespace Logistics.UnitTests.Contracts;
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
