using System.Net;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Staff;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class ContractReturnReviewTests
{
 private sealed class Client : IContractApiClient
 {
  public ContractDetail Current=new(new(1,"CON-TEST",1,"REQ-TEST",1,"QUO-TEST","Khách thử",1,"DRAFT",100,30,70,8,true,null,null,null)
   {InternalReview=new("PENDING_REVIEW",1,1,null,null,null,null,false)},null,new(),[],"RESOLVED",null);
  public List<(string Action,object Input)> Calls=[];
  public Func<Task<ContractDetail>>? Write;
  public Task<ContractDetail> ReadAsync(long id)=>Task.FromResult(Current);
  public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)
  {
   Calls.Add((action,input));if(Write is not null)return Write();
   var state=action switch {"internal-review/submit"=>"PENDING_REVIEW","internal-review/approve"=>"APPROVED","internal-review/return"=>"RETURNED",_=>throw new NotSupportedException()};
   Current=Current with {Contract=Current.Contract with {RowVersion=Current.Contract.RowVersion+1,
    InternalReview=Current.Contract.InternalReview! with {Status=state,ReturnReason=(input as ReturnInternalReviewRequest)?.Reason}}};
   return Task.FromResult(Current);
  }
  public Task<ContractEvidenceLimits> LimitsAsync()=>Task.FromResult(new ContractEvidenceLimits(10,5_000_000,10_000_000));
  public Task<ContractPage> ListAsync(string? search,int page,string? status=null)=>throw new NotSupportedException();
  public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] bytes,string key)=>throw new NotSupportedException();
  public Task<byte[]> DownloadAsync(long id,long file)=>throw new NotSupportedException();
  public Task<string> DepositAsync(long id)=>throw new NotSupportedException();
  public Task<string> CheckDepositAsync(long id)=>throw new NotSupportedException();
 }
 private static async Task<ContractEditorViewModel> Loaded(Client api,string role="Admin",bool enabled=true)
 {
  var session=(IAuthenticationSession)Activator.CreateInstance(typeof(ContractEditorViewModel).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession",true)!)!;
  session.Update(new(1,"fixture",role,false){StaffWorkflowEnabled=enabled});
  var vm=new ContractEditorViewModel(api,session:session);await vm.LoadAsync(1);return vm;
 }
 private static void Click(ContractEditorWindow window,string name)
  =>((IInvokeProvider)new ButtonAutomationPeer((Button)window.FindName(name)).GetPattern(PatternInterface.Invoke)).Invoke();

 [Fact]public void Return_form_opens_without_sending_and_only_confirms_valid_reason()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=await Loaded(api);var window=new ContractEditorWindow(vm){Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   var panel=(FrameworkElement)window.FindName("ReturnReviewPanel");var input=(TextBox)window.FindName("ReturnReasonInput");var confirm=(Button)window.FindName("ConfirmReturnButton");
   Assert.Equal(Visibility.Collapsed,panel.Visibility);Assert.Empty(api.Calls);
   Click(window,"BeginReturnButton");await Idle();
   Assert.Equal(Visibility.Visible,panel.Visibility);Assert.Empty(api.Calls);Assert.False(confirm.IsEnabled);
   Assert.Equal(VerticalAlignment.Top,input.VerticalContentAlignment);Assert.Equal(new Thickness(10,8,10,8),input.Padding);
   input.Text="123123";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
   Assert.Contains("chữ cái",vm.ReviewReasonError);Assert.False(confirm.IsEnabled);
   input.Text="  Bổ sung địa chỉ 25  ";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
   Assert.True(confirm.IsEnabled);Click(window,"ConfirmReturnButton");await Idle();
   var call=Assert.Single(api.Calls);Assert.Equal("internal-review/return",call.Action);
   var command=Assert.IsType<ReturnInternalReviewRequest>(call.Input);Assert.Equal(8,command.RowVersion);Assert.Equal("Bổ sung địa chỉ 25",command.Reason);
   Assert.Equal("RETURNED",vm.Detail!.Contract.InternalReview!.Status);Assert.Equal("Bổ sung địa chỉ 25",vm.ReturnedReason);
   Assert.Equal(Visibility.Collapsed,panel.Visibility);Assert.Empty(vm.ReviewReason);
  }
  finally{window.Close();}
 });
 [Fact]public async Task First_return_call_opens_form_even_if_reason_was_set_beforehand()
 {
  var api=new Client();var vm=await Loaded(api);vm.ReviewReason="Kiểm tra địa chỉ";
  await vm.ReviewAsync("return");Assert.True(vm.IsReturnReviewOpen);Assert.Empty(api.Calls);
  await vm.ReviewAsync("return");Assert.Single(api.Calls);
 }
 [Theory][InlineData(null)][InlineData("")][InlineData(" \t\n")][InlineData("123123")][InlineData("١٢٣٤")][InlineData("--- !!!")]
 public async Task Invalid_reason_never_reaches_api(string? reason)
 {
  var api=new Client();var vm=await Loaded(api);Assert.True(vm.BeginReturnReview());vm.ReviewReason=reason!;
  await vm.ReviewAsync("return");Assert.Empty(api.Calls);Assert.True(vm.IsReturnReviewOpen);Assert.False(vm.CanConfirmReturnReview);Assert.NotEmpty(vm.ReviewReasonError);
 }
 [Theory][InlineData(4000,true)][InlineData(4001,false)]
 public async Task Length_limit_is_applied_before_confirming(int length,bool valid)
 {
  var api=new Client();var vm=await Loaded(api);vm.BeginReturnReview();vm.ReviewReason=new string('Á',length);
  Assert.Equal(valid,vm.CanConfirmReturnReview);await vm.ReviewAsync("return");Assert.Equal(valid?1:0,api.Calls.Count);
 }
 [Fact]public async Task Cancel_does_not_write_and_approval_needs_no_return_reason()
 {
  var api=new Client();var vm=await Loaded(api);vm.BeginReturnReview();vm.ReviewReason="Kiểm tra địa chỉ";
  await vm.ReviewAsync("approve");Assert.Empty(api.Calls);
  vm.CancelReturnReview();Assert.False(vm.IsReturnReviewOpen);Assert.Empty(vm.ReviewReason);Assert.Empty(vm.ReviewReasonError);
  await vm.ReviewAsync("approve");Assert.Equal("internal-review/approve",Assert.Single(api.Calls).Action);Assert.IsType<InternalReviewVersionRequest>(api.Calls[0].Input);
 }
 [Fact]public async Task Submit_shows_decisions_without_opening_reason()
 {
  var api=new Client();api.Current=api.Current with {Contract=api.Current.Contract with {InternalReview=api.Current.Contract.InternalReview! with {Status="NOT_SUBMITTED"}}};
  var vm=await Loaded(api);Assert.Equal(Visibility.Collapsed,vm.ReviewDecisionVisibility);
  await vm.ReviewAsync("submit");Assert.Equal("internal-review/submit",Assert.Single(api.Calls).Action);
  Assert.Equal(Visibility.Visible,vm.ReviewDecisionVisibility);Assert.Equal(Visibility.Collapsed,vm.SubmitReviewVisibility);Assert.False(vm.IsReturnReviewOpen);
 }
 [Theory][InlineData("Staff",true)][InlineData("Admin",false)]
 public async Task Unauthorized_or_disabled_review_cannot_open_or_confirm(string role,bool enabled)
 {
  var api=new Client();var vm=await Loaded(api,role,enabled);Assert.False(vm.BeginReturnReview());
  vm.ReviewReason="Kiểm tra địa chỉ";await vm.ReviewAsync("return");Assert.Empty(api.Calls);
 }
 [Fact]public async Task Double_click_is_ignored_and_conflict_keeps_reason()
 {
  var pending=new TaskCompletionSource<ContractDetail>();var api=new Client{Write=()=>pending.Task};var vm=await Loaded(api);
  vm.BeginReturnReview();vm.ReviewReason="Kiểm tra địa chỉ";var write=vm.ReviewAsync("return");
  await vm.ReviewAsync("return");vm.CancelReturnReview();Assert.Single(api.Calls);Assert.True(vm.IsReturnReviewOpen);Assert.False(vm.CanConfirmReturnReview);
  pending.SetException(new AuthenticationApiException("Fixture conflict",HttpStatusCode.Conflict));await write;
  Assert.True(vm.IsReturnReviewOpen);Assert.Equal("Kiểm tra địa chỉ",vm.ReviewReason);Assert.True(vm.CanConfirmReturnReview);
 }
 [Fact]public async Task New_version_clears_pending_reason()
 {
  var api=new Client();var vm=await Loaded(api);vm.BeginReturnReview();vm.ReviewReason="Kiểm tra địa chỉ";
  api.Current=api.Current with {Contract=api.Current.Contract with {RowVersion=9}};await vm.LoadAsync(1);
  Assert.False(vm.IsReturnReviewOpen);Assert.Empty(vm.ReviewReason);Assert.Empty(api.Calls);
 }
}
