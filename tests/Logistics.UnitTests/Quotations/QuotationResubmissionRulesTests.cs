using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Staff;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationResubmissionRulesTests
{
    private static Quotation Returned()=>new()
    {
        Id=10,RequestId=7,Status=QuotationStatus.Draft,RowVersion=8,VersionNumber=1,
        ValidUntil=new DateTimeOffset(2030,1,8,0,0,0,TimeSpan.Zero),
        InternalReviewStatus=InternalReviewStatus.Returned,
        InternalReviewSubmittedBy=1,InternalReviewSubmittedAt=new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero),
        InternalReviewDecidedBy=2,InternalReviewDecidedAt=new DateTimeOffset(2030,1,2,0,0,0,TimeSpan.Zero),
        InternalReviewReturnReason="Kiểm tra lại đơn giá"
    };
    private static QuotationChargeItem Fee(long id=100,int sequence=1)=>new()
    {Id=id,QuotationId=10,SequenceNumber=sequence,ChargeType=QuotationChargeType.Adjustment,
        Description="Cước vận chuyển",Quantity=1,UnitPrice=1000,Amount=1000};
    private static UpdateQuotationDraftRequest Input(Quotation quote,IReadOnlyList<QuotationChargeItem> fees)=>new()
    {
        RequestId=quote.RequestId,RowVersion=quote.RowVersion,ValidUntil=quote.ValidUntil,
        Items=fees.Select(f=>new QuotationChargeInput{Id=f.Id,ClientKey=Guid.NewGuid(),SequenceNumber=f.SequenceNumber,
            ChargeType=f.ChargeType.ToString().ToUpperInvariant(),Description=f.Description,Quantity=f.Quantity,UnitPrice=f.UnitPrice}).ToList()
    };
    private static void AssertReturned(Quotation quote)
    {
        Assert.Equal(InternalReviewStatus.Returned,quote.InternalReviewStatus);
        Assert.Equal("Kiểm tra lại đơn giá",quote.InternalReviewReturnReason);
        Assert.Equal(1,quote.InternalReviewSubmittedBy);Assert.Equal(2,quote.InternalReviewDecidedBy);
        Assert.Throws<ConflictException>(()=>QuotationResubmissionRules.RequireSubmission(quote));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void CorrectionUsesTheServerPreparedFeesRatherThanDiscardedClientFees(bool serverChanged)
    {
        var quote=Returned();var fees=new[]{Fee()};var input=Input(quote,fees);
        input.Items[0]=new(){ClientKey=Guid.NewGuid(),SequenceNumber=1,ChargeType="ADJUSTMENT",
            Description="Client proposal",Quantity=1,UnitPrice=9999};
        var saved=Input(quote,fees).Items;
        if(serverChanged)saved[0]=new(){ClientKey=Guid.NewGuid(),SequenceNumber=1,ChargeType="ADJUSTMENT",
            Description=fees[0].Description,Quantity=1,UnitPrice=2000};
        Assert.Equal(serverChanged,QuotationResubmissionRules.ApplySavedEdit(quote,fees,input,saved));
        Assert.Equal(serverChanged?InternalReviewStatus.NotSubmitted:InternalReviewStatus.Returned,quote.InternalReviewStatus);
    }
    [Fact]public void ReturnedQuoteCannotBeResubmittedWithoutAnySavedEdit()
    {
        var quote=Returned();var error=Assert.Throws<ConflictException>(()=>QuotationResubmissionRules.RequireSubmission(quote));
        Assert.Contains("chỉnh sửa và lưu",error.Message);AssertReturned(quote);
    }
    [Fact]public void SavingUnchangedContentKeepsReturnStateAndReasonDespiteNewTechnicalVersion()
    {
        var quote=Returned();var fees=new[]{Fee()};var input=Input(quote,fees);
        quote.RowVersion+=10;
        InternalReviewRules.PrepareEdit(quote);
        Assert.False(QuotationResubmissionRules.ApplySavedEdit(quote,fees,input));AssertReturned(quote);
    }
    [Fact]public void RecreatedAndReorderedIdenticalFeesDoNotUnlockSubmission()
    {
        var quote=Returned();var fees=new[]{Fee(),Fee(200,2)};fees[1].Description="Bốc xếp";
        var input=Input(quote,fees);
        input.Items.Reverse();
        for(var i=0;i<input.Items.Count;i++)
        {
            var line=input.Items[i];
            input.Items[i]=new(){Id=null,ClientKey=Guid.NewGuid(),SequenceNumber=i+1,ChargeType=line.ChargeType,
                Description=" \t"+line.Description+"\n",Quantity=line.Quantity,UnitPrice=line.UnitPrice};
        }
        Assert.False(QuotationResubmissionRules.ApplySavedEdit(quote,fees,input));AssertReturned(quote);
    }
    [Fact]public void EquivalentDecimalsTimeOffsetsAndPricingReferenceDoNotCountAsCorrections()
    {
        var quote=Returned();var fees=new[]{Fee()};
        var input=new UpdateQuotationDraftRequest{RequestId=7,RowVersion=8,PricingRuleId=99,
            ValidUntil=quote.ValidUntil.ToOffset(TimeSpan.FromHours(7)),Items=[new()
            {ClientKey=Guid.NewGuid(),Id=100,SequenceNumber=1,ChargeType="ADJUSTMENT",Description="Cước vận chuyển",Quantity=1.000m,UnitPrice=1000.00m}]};
        Assert.False(QuotationResubmissionRules.ApplySavedEdit(quote,fees,input));AssertReturned(quote);
    }
    [Theory][InlineData("description")][InlineData("quantity")][InlineData("price")]
    [InlineData("expiry")][InlineData("type")][InlineData("add")][InlineData("remove")][InlineData("same-total")]
    public void ActualContentChangesRequireANewReviewAndClearCurrentDecisionFields(string change)
    {
        var quote=Returned();var fees=new[]{Fee()};var original=Input(quote,fees);var line=original.Items[0];
        var input=new UpdateQuotationDraftRequest{RequestId=7,RowVersion=8,
            ValidUntil=change=="expiry"?quote.ValidUntil.AddMinutes(1):quote.ValidUntil,
            Items=change=="remove"?[]:[new()
            {
                ClientKey=line.ClientKey,Id=line.Id,SequenceNumber=1,
                ChargeType=change=="type"?"OUTSIDE_AREA":line.ChargeType,
                Description=change=="description"?"Cước vận chuyển lạnh":line.Description,
                Quantity=change is "quantity" or "same-total"?2:line.Quantity,
                UnitPrice=change=="same-total"?500:change=="price"?1200:line.UnitPrice
            }]};
        if(change=="add")input.Items.Add(new(){ClientKey=Guid.NewGuid(),SequenceNumber=2,
            ChargeType="ADJUSTMENT",Description="Phí bốc xếp",Quantity=1,UnitPrice=200});
        Assert.True(QuotationResubmissionRules.ApplySavedEdit(quote,fees,input));
        Assert.Equal(InternalReviewStatus.NotSubmitted,quote.InternalReviewStatus);
        Assert.Null(quote.InternalReviewSubmittedBy);Assert.Null(quote.InternalReviewSubmittedAt);
        Assert.Null(quote.InternalReviewDecidedBy);Assert.Null(quote.InternalReviewDecidedAt);Assert.Null(quote.InternalReviewReturnReason);
        Assert.Equal(QuotationStatus.Draft,quote.Status);Assert.Equal(8,quote.RowVersion);Assert.Equal(1,quote.VersionNumber);
        QuotationResubmissionRules.RequireSubmission(quote);
    }
    [Fact]public void FeeMultiplicityMattersEvenWhenTheNumberOfRowsIsUnchanged()
    {
        var quote=Returned();var fees=new[]{Fee(),Fee(200,2)};fees[1].UnitPrice=500;
        var input=Input(quote,fees);input.Items[1]=new(){ClientKey=Guid.NewGuid(),Id=200,SequenceNumber=2,
            ChargeType="ADJUSTMENT",Description="Cước vận chuyển",Quantity=1,UnitPrice=1000};
        Assert.True(QuotationResubmissionRules.ApplySavedEdit(quote,fees,input));
    }
    [Fact]public void ExistingReviewLocksAndContractBehaviorRemainInPlace()
    {
        var quote=Returned();quote.InternalReviewStatus=InternalReviewStatus.PendingReview;
        Assert.Throws<ConflictException>(()=>InternalReviewRules.PrepareEdit(quote));
        var contract=new Contract{InternalReviewStatus=InternalReviewStatus.Returned,InternalReviewReturnReason="Lý do hợp đồng"};
        InternalReviewRules.PrepareEdit(contract);
        Assert.Equal(InternalReviewStatus.Returned,contract.InternalReviewStatus);Assert.Equal("Lý do hợp đồng",contract.InternalReviewReturnReason);
    }
    [Fact]public void ASecondReturnRequiresAnotherCorrection()
    {
        var quote=Returned();var fee=Fee();var input=Input(quote,[fee]);
        input.Items[0]=new(){ClientKey=Guid.NewGuid(),Id=100,SequenceNumber=1,ChargeType="ADJUSTMENT",
            Description=fee.Description,Quantity=1,UnitPrice=1200};
        Assert.True(QuotationResubmissionRules.ApplySavedEdit(quote,[fee],input));
        fee.UnitPrice=1200;
        quote.InternalReviewStatus=InternalReviewStatus.Returned;
        quote.InternalReviewReturnReason="Kiểm tra lại đơn giá";quote.InternalReviewSubmittedBy=1;quote.InternalReviewDecidedBy=2;
        Assert.False(QuotationResubmissionRules.ApplySavedEdit(quote,[fee],Input(quote,[fee])));AssertReturned(quote);
    }
}
