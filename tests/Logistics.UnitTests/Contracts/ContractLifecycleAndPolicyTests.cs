using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractDraftLockTests
{
 [Theory][InlineData(InternalReviewStatus.PendingReview)]
 public void Reviewed_contract_cannot_be_saved_and_review_metadata_stays_unchanged(InternalReviewStatus status)
 {
  var contract=new Contract{Status=ContractStatus.Draft,InternalReviewStatus=status,RowVersion=7,InternalReviewSubmittedBy=1,InternalReviewDecidedBy=2};
  Assert.Throws<ConflictException>(()=>ContractLifecycleRules.RequireDraftEdit(contract));
  Assert.Equal(status,contract.InternalReviewStatus);Assert.Equal(7,contract.RowVersion);Assert.Equal(2,contract.InternalReviewDecidedBy);
 }
 [Theory][InlineData(InternalReviewStatus.Approved)][InlineData(InternalReviewStatus.NotSubmitted)][InlineData(InternalReviewStatus.Returned)]
 public void Editable_drafts_keep_their_review_status(InternalReviewStatus status)
 {
  var contract=new Contract{Status=ContractStatus.Draft,InternalReviewStatus=status};
  ContractLifecycleRules.RequireDraftEdit(contract);Assert.Equal(status,contract.InternalReviewStatus);
 }
 [Theory][InlineData(ContractStatus.Active)][InlineData(ContractStatus.PendingConfirmation)][InlineData(ContractStatus.Superseded)]
 public void Non_draft_contract_cannot_be_saved(ContractStatus status)
  =>Assert.Throws<ConflictException>(()=>ContractLifecycleRules.RequireDraftEdit(new(){Status=status}));
}

public sealed class ContractSourcePolicyTests
{
    [Fact] public void Deposit_defaults_to_configured_30_percent_and_rounds_once_to_whole_vnd()
    {
        var options = new ContractBusinessOptions();
        var snapshot = ContractBusinessPolicy.AtCreation(100005m, options);
        Assert.Equal(30m, snapshot.Percentage); Assert.Equal(30002m, snapshot.Deposit); Assert.Equal(70003m, snapshot.Remaining);
        options.DepositPercentage = 20;
        Assert.Equal(30m, snapshot.Percentage); Assert.Equal(30002m, snapshot.Deposit);
        Assert.Equal(20001m, ContractBusinessPolicy.AtCreation(100005m, options).Deposit);
    }
    [Fact] public void Deposit_rejects_fractional_or_out_of_range_total_without_rounding_it()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ContractBusinessPolicy.CalculateDeposit(100.5m, 30));
        Assert.Throws<ArgumentOutOfRangeException>(() => ContractBusinessPolicy.CalculateDeposit(decimal.MaxValue, 30));
    }
    [Fact] public void Deadline_uses_first_success_not_active_link_or_retry_time()
    {
        var first = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        Assert.Null(ContractBusinessPolicy.DepositDueAt(null, null));
        var due = ContractBusinessPolicy.DepositDueAt(first, null);
        Assert.Equal(first.AddHours(48), due);
        Assert.Equal(due, ContractBusinessPolicy.DepositDueAt(first.AddDays(1), due));
    }
    [Theory] [InlineData(ContractStatus.Superseded)] [InlineData(ContractStatus.Rejected)] [InlineData(ContractStatus.RevisionRequested)]
    public void Current_pointer_cannot_point_at_historical_or_legacy_revision_state(ContractStatus status)
        => Assert.Equal(CurrentContractState.NeedsReview, ContractFoundationRules.Resolve(1, [new(1, status)]).State);
    [Fact] public void Explicitly_superseded_history_does_not_invent_a_current_contract()
    {
        var result = ContractFoundationRules.Resolve(null, [new(1, ContractStatus.Superseded)]);
        Assert.Equal(CurrentContractState.None, result.State); Assert.Null(result.ContractId);
    }
    [Fact] public void Active_cannot_be_replaced_and_superseded_cannot_be_signed()
    {
        Assert.False(ContractLifecycleRules.CanReplace(new() { Status = ContractStatus.Active }));
        Assert.False(ContractLifecycleRules.CanRecordSigning(new() { Id = 1, Status = ContractStatus.Superseded }, 1));
    }
    [Fact] public void Contract_source_requires_accepted_correct_request_and_total()
    {
        var q = new Quotation { RequestId = 1, Status = QuotationStatus.Accepted, TotalAmount = 100 };
        Assert.True(ContractLifecycleRules.CanCreateFrom(q, 1, 100));
        Assert.False(ContractLifecycleRules.CanCreateFrom(q, 2, 100));
        Assert.False(ContractLifecycleRules.CanCreateFrom(q, 1, 101));
        q.Status = QuotationStatus.Sent; Assert.False(ContractLifecycleRules.CanCreateFrom(q, 1, 100));
    }
    [Fact] public void Rejection_requires_pending_contract_admin_actor_and_nonblank_reason()
    {
        var c = new Contract { Status = ContractStatus.PendingConfirmation };
        Assert.Empty(ContractLifecycleRules.ValidateRejection(c, 1, "Customer declined"));
        Assert.Contains("Actor", ContractLifecycleRules.ValidateRejection(c, null, "declined").Keys);
        Assert.Contains("Reason", ContractLifecycleRules.ValidateRejection(c, 1, " ").Keys);
    }
    private sealed class Parser(bool valid) : IContractEvidenceContentInspector
    {
        public Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes, ContractEvidenceFormat expectedFormat, CancellationToken cancellationToken)
            => Task.FromResult(valid); // Test orchestration only, not a real decoder.
    }
    private static ContractEvidenceFile File(int order, int size = 1) => new(order, "page.pdf", "application/pdf", new byte[size]);
    [Fact] public async Task Evidence_requires_real_content_inspector_not_filename_or_mime_only()
    {
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([File(1)], new(), null));
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([File(1)], new(), new Parser(false)));
    }
    [Fact] public async Task Evidence_limits_and_order_are_checked_without_mutating_bytes()
    {
        var bytes = new byte[] { 1, 2, 3 }; var file = new ContractEvidenceFile(1, "page.png", "image/png", bytes);
        Assert.Empty(await ContractEvidencePolicy.ValidateAsync([file], new(), new Parser(true)));
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([File(1), File(1)], new(), new Parser(true)));
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync(Enumerable.Range(1, 11).Select(i => File(i)).ToArray(), new(), new Parser(true)));
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([File(1, 5_000_001)], new(), new Parser(true)));
        Assert.Empty(await ContractEvidencePolicy.ValidateAsync([File(1, 5_000_000), File(2, 5_000_000)], new(), new Parser(true)));
        Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([File(1, 5_000_000), File(2, 5_000_000), File(3)], new(), new Parser(true)));
    }
}

public sealed class ContractFoundationRulesTests
{
    [Theory][InlineData(4000, true)][InlineData(4001, false)]
    public void Rejection_reason_limit_reports_the_reason_field(int length, bool allowed)
    {
        var errors = ContractLifecycleRules.ValidateRejection(new Contract { Status = ContractStatus.PendingConfirmation }, 1, new string('a', length));
        Assert.Equal(!allowed, errors.ContainsKey("Reason"));
    }

    [Fact]
    public void Missing_pointer_is_unknown_even_with_only_one_old_active_contract()
    {
        var r = ContractFoundationRules.Resolve(null, [new(9, ContractStatus.Active)]);
        Assert.Equal(CurrentContractState.NeedsReview, r.State); Assert.False(r.CanProceed);
    }

    [Fact]
    public void Explicit_current_does_not_hide_other_active_history()
    {
        Assert.False(ContractFoundationRules.Resolve(10, [new(10, ContractStatus.Draft), new(9, ContractStatus.Active)]).CanProceed);
        Assert.Equal(CurrentContractState.Resolved, ContractFoundationRules.Resolve(9, [new(9, ContractStatus.Active), new(10, ContractStatus.Draft)]).State);
        Assert.Equal(CurrentContractState.None, ContractFoundationRules.Resolve(null, []).State);
    }
}
