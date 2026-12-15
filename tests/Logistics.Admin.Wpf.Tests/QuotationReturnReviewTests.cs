using System.Net;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class QuotationReturnReviewTests
{
    private sealed class Client : IQuotationApiClient
    {
        public QuotationDetailResponse Current = new(
            new(1,"QUO-TEST",7,"REQ-TEST","Khách mẫu",1,"Draft",100,0,100,DateTimeOffset.MaxValue,null,8)
                {InternalReview=new("PENDING_REVIEW",1,1,null,null,null,null,false)},
            null,null,"test@example.invalid","0901234567",true,true,DateTimeOffset.MinValue,DateTimeOffset.MinValue,
            [new(1,"ADJUSTMENT","Phí vận chuyển",1,100,100,1)],null);
        public List<(string Action,object Input)> Calls = [];
        public Func<Task<QuotationDetailResponse>>? Write;
        public Task<QuotationDetailResponse> ReviewAsync(long id,string action,object input,string key)
        {
            Calls.Add((action,input));
            if(Write is not null)return Write();
            Current=Current with {Quotation=Current.Quotation with
            {
                RowVersion=Current.Quotation.RowVersion+1,
                InternalReview=Current.Quotation.InternalReview! with
                {Status=action switch {"return"=>"RETURNED","approve"=>"APPROVED",_=>"PENDING_REVIEW"},
                    ReturnReason=(input as ReturnInternalReviewRequest)?.Reason}
            }};
            return Task.FromResult(Current);
        }
        public Task<QuotationDetailResponse> GetByIdAsync(long id)=>Task.FromResult(Current);
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery q)=>throw new NotSupportedException();
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input)=>throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id,UpdateQuotationDraftRequest input)=>throw new NotSupportedException();
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search,int page)=>throw new NotSupportedException();
    }
    private static async Task<QuotationListViewModel> Loaded(Client api,string role="Admin",bool enabled=true)
    {
        var session=(IAuthenticationSession)Activator.CreateInstance(typeof(QuotationListViewModel).Assembly
            .GetType("Logistics.Admin.Wpf.Services.AuthenticationSession",throwOnError:true)!)!;
        session.Update(new(1,"fixture",role,false){StaffWorkflowEnabled=enabled});
        var vm=new QuotationListViewModel(api,session){Selected=api.Current.Quotation};
        await vm.LoadDetailAsync();return vm;
    }
    private static void Click(QuotationDetailWindow window,string name)
        =>((IInvokeProvider)new ButtonAutomationPeer((Button)window.FindName(name)).GetPattern(PatternInterface.Invoke)).Invoke();

    [Fact]public void ReturnIsHiddenUntilRequestedAndRequiresValidReasonBeforeConfirming()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client();var vm=await Loaded(api);
        var window=new QuotationDetailWindow(vm){Opacity=0,ShowActivated=false};
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            var panel=(FrameworkElement)window.FindName("ReturnReviewPanel");
            var input=(TextBox)window.FindName("ReturnReasonInput");
            var confirm=(Button)window.FindName("ConfirmReturnButton");
            Assert.Equal(Visibility.Collapsed,panel.Visibility);Assert.Empty(api.Calls);
            Click(window,"BeginReturnButton");await Idle();window.UpdateLayout();
            Assert.Equal(Visibility.Visible,panel.Visibility);Assert.Empty(api.Calls);
            Assert.False(confirm.IsEnabled);Assert.Equal(VerticalAlignment.Top,input.VerticalContentAlignment);
            Assert.Equal(new Thickness(10,8,10,8),input.Padding);Assert.Empty(vm.ReviewReasonError);
            input.Text="12345";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
            Assert.Contains("chữ cái",vm.ReviewReasonError);Assert.False(confirm.IsEnabled);Assert.Empty(api.Calls);
            input.Text="  Sai đơn giá 10%  ";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
            Assert.Empty(vm.ReviewReasonError);Assert.True(confirm.IsEnabled);
            Click(window,"ConfirmReturnButton");await Idle();
            var call=Assert.Single(api.Calls);Assert.Equal("return",call.Action);
            var command=Assert.IsType<ReturnInternalReviewRequest>(call.Input);
            Assert.Equal(8,command.RowVersion);Assert.Equal("Sai đơn giá 10%",command.Reason);
            Assert.Equal("RETURNED",vm.Detail!.Quotation.InternalReview!.Status);
            Assert.Equal("Sai đơn giá 10%",vm.ReturnedReason);Assert.Empty(vm.ReviewReason);
            Assert.Equal(Visibility.Collapsed,panel.Visibility);Assert.False(vm.CanConfirmReturnReview);
            Assert.False(((Button)window.FindName("SubmitReviewButton")).IsEnabled);
            Assert.True(vm.CanEditDetail);Assert.Contains("chỉnh sửa và lưu",vm.ResubmissionNotice);
            await vm.ReviewAsync("submit");Assert.Single(api.Calls);
        }
        finally{window.Close();}
    });

    [Fact]public void CancellingDoesNotReturnQuoteAndApprovalNeedsNoReason()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client();var vm=await Loaded(api);
        var window=new QuotationDetailWindow(vm){Opacity=0,ShowActivated=false};
        try
        {
            window.Show();await Idle();Click(window,"BeginReturnButton");await Idle();
            vm.ReviewReason="Kiểm tra lại giá";Click(window,"CancelReturnButton");await Idle();
            Assert.False(vm.IsReturnReviewOpen);Assert.Empty(vm.ReviewReason);Assert.Empty(api.Calls);
            Assert.Equal("PENDING_REVIEW",vm.Detail!.Quotation.InternalReview!.Status);
            Click(window,"ApproveReviewButton");await Idle();
            var call=Assert.Single(api.Calls);Assert.Equal("approve",call.Action);
            Assert.IsType<InternalReviewVersionRequest>(call.Input);
            Assert.Equal("APPROVED",vm.Detail!.Quotation.InternalReview!.Status);Assert.False(vm.IsReturnReviewOpen);
        }
        finally{window.Close();}
    });

    [Fact]public async Task SubmissionDoesNotOpenReturnForm()
    {
        var api=new Client();api.Current=api.Current with {Quotation=api.Current.Quotation with
            {InternalReview=api.Current.Quotation.InternalReview! with {Status="NOT_SUBMITTED"}}};
        var vm=await Loaded(api);Assert.True(vm.CanSubmitReview);
        await vm.ReviewAsync("submit");
        Assert.Equal("submit",Assert.Single(api.Calls).Action);
        Assert.Equal("PENDING_REVIEW",vm.Detail!.Quotation.InternalReview!.Status);
        Assert.False(vm.IsReturnReviewOpen);Assert.Empty(vm.ReviewReason);
    }

    [Theory][InlineData(null)][InlineData("")][InlineData(" \t\n")][InlineData("123456")]
    [InlineData("١٢٣٤٥")][InlineData("--- !!!")][InlineData("😀😀")]
    public async Task InvalidReasonNeverCallsApi(string? reason)
    {
        var api=new Client();var vm=await Loaded(api);Assert.True(vm.BeginReturnReview());
        vm.ReviewReason=reason!;await vm.ReviewAsync("return");
        Assert.False(vm.CanConfirmReturnReview);Assert.NotEmpty(vm.ReviewReasonError);Assert.Empty(api.Calls);
        Assert.True(vm.IsReturnReviewOpen);
    }
    [Theory][InlineData(4000,true)][InlineData(4001,false)]
    public async Task ExistingReasonLengthLimitIsKept(int length,bool valid)
    {
        var api=new Client();var vm=await Loaded(api);vm.BeginReturnReview();vm.ReviewReason=new string('Á',length);
        Assert.Equal(valid,vm.CanConfirmReturnReview);await vm.ReviewAsync("return");Assert.Equal(valid?1:0,api.Calls.Count);
    }
    [Theory][InlineData("Staff",true)][InlineData("Admin",false)]
    public async Task UnavailableReviewCannotOpenReturnForm(string role,bool enabled)
    {
        var api=new Client();var vm=await Loaded(api,role,enabled);
        Assert.False(vm.BeginReturnReview());vm.ReviewReason="Kiểm tra giá";
        await vm.ReviewAsync("return");Assert.Empty(api.Calls);Assert.False(vm.IsReturnReviewOpen);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task PendingWriteCannotBeRepeatedAndFailurePreservesReason(bool conflict)
    {
        var pending=new TaskCompletionSource<QuotationDetailResponse>();
        var api=new Client{Write=()=>pending.Task};var vm=await Loaded(api);
        vm.BeginReturnReview();vm.ReviewReason="Kiểm tra đơn giá";
        var write=vm.ReviewAsync("return");await vm.ReviewAsync("return");vm.CancelReturnReview();
        Assert.Single(api.Calls);Assert.True(vm.IsBusy);Assert.True(vm.IsReturnReviewOpen);Assert.False(vm.CanConfirmReturnReview);
        pending.SetException(new AuthenticationApiException("Lỗi thử nghiệm",conflict?HttpStatusCode.Conflict:HttpStatusCode.ServiceUnavailable));
        await write;Assert.False(vm.IsBusy);Assert.True(vm.IsReturnReviewOpen);Assert.True(vm.CanConfirmReturnReview);
        Assert.Equal("Kiểm tra đơn giá",vm.ReviewReason);Assert.Equal(8,vm.Detail!.Quotation.RowVersion);
    }
    [Fact]public async Task SelectingAnotherQuoteClearsUnsentReason()
    {
        var api=new Client();var vm=await Loaded(api);vm.BeginReturnReview();vm.ReviewReason="Kiểm tra đơn giá";
        vm.Selected=api.Current.Quotation with {Id=2};
        Assert.False(vm.IsReturnReviewOpen);Assert.Empty(vm.ReviewReason);Assert.Empty(vm.ReviewReasonError);Assert.Empty(api.Calls);
    }
    [Fact]public async Task OnlyAConfirmedServerCorrectionUnlocksResubmissionAndAnotherReturnLocksItAgain()
    {
        var api=new Client();api.Current=api.Current with {Quotation=api.Current.Quotation with
            {InternalReview=api.Current.Quotation.InternalReview! with {Status="RETURNED",ReturnReason="Sai đơn giá"}}};
        var vm=await Loaded(api);Assert.True(vm.CanEditDetail);Assert.False(vm.CanSubmitReview);
        Assert.Equal("Gửi duyệt lại",vm.SubmitReviewLabel);
        await vm.ReviewAsync("submit");Assert.Empty(api.Calls);
        // An unchanged save can advance RowVersion; that alone must not unlock the UI.
        api.Current=api.Current with {Quotation=api.Current.Quotation with {RowVersion=9}};
        await vm.LoadDetailAsync();Assert.False(vm.CanSubmitReview);Assert.Equal("Sai đơn giá",vm.ReturnedReason);
        await vm.ReviewAsync("submit");Assert.Empty(api.Calls);
        api.Current=api.Current with {Quotation=api.Current.Quotation with
            {RowVersion=10,InternalReview=new("NOT_SUBMITTED",1,null,null,null,null,null,false)}};
        await vm.LoadDetailAsync();Assert.True(vm.CanSubmitReview);Assert.Empty(vm.ResubmissionNotice);
        await vm.ReviewAsync("submit");Assert.Equal("submit",Assert.Single(api.Calls).Action);
        Assert.False(vm.CanSubmitReview);Assert.False(vm.CanEditDetail);Assert.True(vm.CanDecideReview);
        vm.BeginReturnReview();vm.ReviewReason="Thiếu phí bốc xếp";await vm.ReviewAsync("return");
        Assert.Equal(2,api.Calls.Count);Assert.False(vm.CanSubmitReview);Assert.True(vm.CanEditDetail);
        await vm.ReviewAsync("submit");Assert.Equal(2,api.Calls.Count);
    }
}
