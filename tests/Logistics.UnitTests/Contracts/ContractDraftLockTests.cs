using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractDraftLockTests
{
 [Theory][InlineData(InternalReviewStatus.Approved)][InlineData(InternalReviewStatus.PendingReview)]
 public void Reviewed_contract_cannot_be_saved_and_review_metadata_stays_unchanged(InternalReviewStatus status)
 {
  var contract=new Contract{Status=ContractStatus.Draft,InternalReviewStatus=status,RowVersion=7,InternalReviewSubmittedBy=1,InternalReviewDecidedBy=2};
  Assert.Throws<ConflictException>(()=>ContractLifecycleRules.RequireDraftEdit(contract));
  Assert.Equal(status,contract.InternalReviewStatus);Assert.Equal(7,contract.RowVersion);Assert.Equal(2,contract.InternalReviewDecidedBy);
 }
 [Theory][InlineData(InternalReviewStatus.NotSubmitted)][InlineData(InternalReviewStatus.Returned)]
 public void Editable_drafts_keep_their_review_status(InternalReviewStatus status)
 {
  var contract=new Contract{Status=ContractStatus.Draft,InternalReviewStatus=status};
  ContractLifecycleRules.RequireDraftEdit(contract);Assert.Equal(status,contract.InternalReviewStatus);
 }
 [Theory][InlineData(ContractStatus.Active)][InlineData(ContractStatus.PendingConfirmation)][InlineData(ContractStatus.Superseded)]
 public void Non_draft_contract_cannot_be_saved(ContractStatus status)
  =>Assert.Throws<ConflictException>(()=>ContractLifecycleRules.RequireDraftEdit(new(){Status=status}));
}
