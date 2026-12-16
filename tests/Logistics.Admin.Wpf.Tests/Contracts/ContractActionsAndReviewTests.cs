using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Staff;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;
using System.Net;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class ContractDocumentActionTests
{
 private sealed class Client : IContractApiClient
 {
  public ContractDetail Current=new(new(1,"CON-TEST",1,"REQ-TEST",1,"QUO-TEST","Khách thử",1,"PENDING_CONFIRMATION",100,30,70,8,true,null,null,null),null,new(),
   [new(1,"official.pdf","application/pdf",100,1,"pdf-hash","EXPORTED_FOR_SIGNATURE"),
    new(2,"signed-1.pdf","application/pdf",100,1,"e1","SIGNED_EVIDENCE"),
    new(3,"signed-2.pdf","application/pdf",100,2,"e2","SIGNED_EVIDENCE"),
    new(4,"signed-3.pdf","application/pdf",100,3,"e3","SIGNED_EVIDENCE")],"RESOLVED",null);
  public List<(string Action,object Input)> Writes=[];public List<long> Downloads=[];
  public Func<Task<byte[]>>? Download;
  public Task<ContractDetail> ReadAsync(long id)=>Task.FromResult(Current);
  public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)
  {
   Writes.Add((action,input));var files=Current.Files;
   if(input is ContractFileOrderInput order)
    files=files.Select(f=>f.Purpose=="SIGNED_EVIDENCE"?f with {Position=order.FileIds.ToList().IndexOf(f.Id)+1}:f).ToArray();
   else if(action.EndsWith("/delete",StringComparison.Ordinal))
    files=files.Where(f=>f.Id!=long.Parse(action.Split('/')[1])).ToArray();
   Current=Current with {Contract=Current.Contract with {RowVersion=Current.Contract.RowVersion+1},Files=files};return Task.FromResult(Current);
  }
  public Task<ContractEvidenceLimits> LimitsAsync()=>Task.FromResult(new ContractEvidenceLimits(10,5_000_000,10_000_000));
  public Task<ContractPage> ListAsync(string? search,int page,string? status=null)=>throw new NotSupportedException();
  public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] bytes,string key)=>throw new NotSupportedException();
  public Task<byte[]> DownloadAsync(long id,long file){Downloads.Add(file);return Download?.Invoke()??Task.FromResult(new byte[]{1,2});}
  public Task<string> DepositAsync(long id)=>Task.FromResult("fixture");
  public Task<string> CheckDepositAsync(long id)=>Task.FromResult("fixture");
 }
 private static async Task<ContractEditorViewModel> Loaded(Client api)
 {var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);await vm.LoadLimitsAsync();return vm;}
 private static void Click(ContractEditorWindow window,string name)
  =>((IInvokeProvider)new ButtonAutomationPeer((Button)window.FindName(name)).GetPattern(PatternInterface.Invoke)).Invoke();

 [Fact]public void Selection_is_visible_and_only_applicable_document_actions_are_enabled()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=await Loaded(api);var window=new ContractEditorWindow(vm){Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   var pdf=(DataGrid)window.FindName("ExportedFilesGrid");var evidence=(DataGrid)window.FindName("FilesGrid");
   var download=(Button)window.FindName("DownloadDocumentButton");var delete=(Button)window.FindName("DeleteEvidenceButton");
   var up=(Button)window.FindName("MoveEvidenceUpButton");var down=(Button)window.FindName("MoveEvidenceDownButton");
   Assert.False(download.IsEnabled);Assert.False(delete.IsEnabled);Assert.False(up.IsEnabled);Assert.False(down.IsEnabled);
   Assert.Equal(DataGridSelectionUnit.FullRow,pdf.SelectionUnit);Assert.Equal(DataGridSelectionUnit.FullRow,evidence.SelectionUnit);
   pdf.SelectedIndex=0;await Idle();window.UpdateLayout();
   Assert.Equal(1,vm.SelectedDocument!.Id);Assert.True(download.IsEnabled);Assert.False(delete.IsEnabled);Assert.False(up.IsEnabled);Assert.False(down.IsEnabled);
   var row=Assert.IsType<DataGridRow>(pdf.ItemContainerGenerator.ContainerFromIndex(0));
   Assert.Equal(Color.FromRgb(191,219,254),Assert.IsType<SolidColorBrush>(row.Background).Color);Assert.Equal(FontWeights.SemiBold,row.FontWeight);
   download.Focus();await Idle();Assert.Equal(Color.FromRgb(191,219,254),Assert.IsType<SolidColorBrush>(row.Background).Color);
   evidence.SelectedIndex=1;await Idle();
   Assert.Null(pdf.SelectedItem);Assert.Equal(3,vm.SelectedDocument!.Id);Assert.True(delete.IsEnabled);Assert.True(up.IsEnabled);Assert.True(down.IsEnabled);
   Click(window,"MoveEvidenceUpButton");await Idle();
   Assert.Equal("evidence/order",Assert.Single(api.Writes).Action);
   Assert.Equal(new long[]{3,2,4},Assert.IsType<ContractFileOrderInput>(api.Writes[0].Input).FileIds);
   Assert.Equal(3,vm.SelectedDocument!.Id);Assert.False(up.IsEnabled);Assert.True(down.IsEnabled);
   Click(window,"DeleteEvidenceButton");await Idle();
   Assert.Equal("evidence/3/delete",api.Writes[1].Action);Assert.Null(vm.SelectedDocument);Assert.False(download.IsEnabled);Assert.False(delete.IsEnabled);
   Assert.Contains(vm.Files,f=>f.Id==1&&f.Purpose=="EXPORTED_FOR_SIGNATURE");
  }
  finally{window.Close();}
 });
 [Theory][InlineData(1,false,false)][InlineData(2,false,true)][InlineData(3,true,true)][InlineData(4,true,false)]
 public async Task Moving_depends_on_selected_evidence_position(long id,bool up,bool down)
 {
  var api=new Client();var vm=await Loaded(api);vm.SelectedDocument=vm.Files.Single(f=>f.Id==id);
  Assert.Equal(up,vm.CanMoveEvidenceUp);Assert.Equal(down,vm.CanMoveEvidenceDown);Assert.Equal(id!=1,vm.CanDeleteEvidence);Assert.True(vm.CanDownloadDocument);
 }
 [Fact]public async Task A_single_evidence_file_cannot_move_either_direction()
 {
  var api=new Client();api.Current=api.Current with {Files=api.Current.Files.Where(f=>f.Id<=2).ToArray()};
  var vm=await Loaded(api);vm.SelectedDocument=vm.EvidenceFiles.Single();Assert.True(vm.CanDeleteEvidence);Assert.False(vm.CanMoveEvidenceUp);Assert.False(vm.CanMoveEvidenceDown);
  vm.SelectedDocument=null;Assert.False(vm.CanDownloadDocument);Assert.False(vm.CanDeleteEvidence);
 }
 [Theory][InlineData("DRAFT",true)][InlineData("ACTIVE",true)][InlineData("PENDING_CONFIRMATION",false)]
 public async Task Other_stages_allow_download_but_disable_evidence_changes(string status,bool current)
 {
  var api=new Client();api.Current=api.Current with {Contract=api.Current.Contract with {Status=status,IsCurrent=current}};
  var vm=await Loaded(api);vm.SelectedDocument=vm.EvidenceFiles.First();
  Assert.True(vm.CanDownloadDocument);Assert.False(vm.CanDeleteEvidence);Assert.False(vm.CanMoveEvidenceUp);Assert.False(vm.CanMoveEvidenceDown);Assert.False(vm.CanUpload);
 }
 [Fact]public async Task Official_pdf_and_stale_selection_cannot_be_deleted()
 {
  var api=new Client();var vm=await Loaded(api);await vm.DeleteAsync(1);await vm.DeleteAsync(999);Assert.Empty(api.Writes);
  vm.SelectedDocument=vm.Files[0] with {Id=999};Assert.False(vm.CanDownloadDocument);Assert.False(vm.CanDeleteEvidence);
  await Assert.ThrowsAsync<InvalidOperationException>(()=>vm.DownloadAsync(vm.SelectedDocument));Assert.Empty(api.Downloads);
 }
 [Fact]public async Task Download_disables_actions_until_finished_and_keeps_captured_file()
 {
  var gate=new TaskCompletionSource<byte[]>();var api=new Client{Download=()=>gate.Task};var vm=await Loaded(api);
  vm.SelectedDocument=vm.Files[0];var download=vm.DownloadAsync(vm.SelectedDocument);
  Assert.True(vm.IsBusy);Assert.False(vm.CanDownloadDocument);Assert.False(vm.CanDeleteEvidence);Assert.False(vm.CanUpload);Assert.False(vm.CanPending);
  vm.SelectedDocument=vm.EvidenceFiles.First();Assert.Equal(1,Assert.Single(api.Downloads));
  gate.SetResult([1,2]);Assert.Equal(new byte[]{1,2},await download);Assert.False(vm.IsBusy);Assert.True(vm.CanDownloadDocument);
 }
 [Fact]public async Task Reload_clears_old_selection()
 {
  var api=new Client();var vm=await Loaded(api);vm.SelectedDocument=vm.Files[0];await vm.LoadAsync(1);
  Assert.Null(vm.SelectedDocument);Assert.False(vm.CanDownloadDocument);Assert.False(vm.CanDeleteEvidence);
 }
 [Theory][InlineData(10,100)][InlineData(1,10_000_000)]
 public async Task Upload_is_disabled_when_evidence_capacity_is_full(int count,long bytes)
 {
  var api=new Client();api.Current=api.Current with {Files=Enumerable.Range(1,count).Select(i=>new ContractFileInfo(i,"test.pdf","application/pdf",bytes,i,"hash","SIGNED_EVIDENCE")).ToArray()};
  var vm=await Loaded(api);Assert.False(vm.CanUpload);
 }
}

[Collection("Contract editor window")]
public sealed class ContractExportReviewTests
{
 private static readonly ContractTermsInput FullTerms=new(){CustomerAddress="Long An",CustomerRepresentative="Khách thử",IssuerName="Tuấn Anh",IssuerAddress="Bình Dương",IssuerTaxCode="0987654321876",IssuerRepresentative="Toàn",IssuerTitle="Nhân viên",IssuerPhone="0987654321",LegalTerms="Điều khoản vận chuyển đã được thống nhất."};
 private static ContractDetail Detail(string review="APPROVED",string state="DRAFT",bool current=true,string resolution="RESOLVED")
 {
  var terms=FullTerms;
  var snapshot=new ContractSnapshotData(1,1,1,1,new(1,"Khách thử",terms.CustomerAddress,null,"test@example.invalid","0901234567","INDIVIDUAL"),
   new(null,terms.IssuerName,terms.IssuerAddress,terms.IssuerTaxCode,null,terms.IssuerPhone),
   [new(1,"PICKUP",1,"Điểm lấy",10,106),new(2,"DELIVERY",2,"Điểm giao",11,107)],
   [new(1,"Hàng thử",1,2,1,"kiện")],[new("Cước vận chuyển",1,100,100)],new(100,30,30,70),terms.LegalTerms,null,new(48,"FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS",true));
  return new(new(1,"CON-TEST",1,"REQ-TEST",1,"QUO-TEST","Khách thử",1,state,100,30,70,8,current,null,null,null)
   {InternalReview=new(review,1,1,null,2,null,null,false)},snapshot,terms,[],resolution,null);
 }
 private sealed class Client : IContractApiClient
 {
  public ContractDetail Current=Detail();public List<string> Calls=[];public Func<Task<ContractDetail>>? Write;
  public Task<ContractDetail> ReadAsync(long id)=>Task.FromResult(Current);
  public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)
  {
   Calls.Add(action);if(Write is not null)return Write();
   Current=Current with {Contract=Current.Contract with {Status="PENDING_CONFIRMATION",RowVersion=9},Files=[new(1,"CON-TEST.pdf","application/pdf",100,1,"fake-hash","EXPORTED_FOR_SIGNATURE")]};
   return Task.FromResult(Current);
  }
  public Task<ContractEvidenceLimits> LimitsAsync()=>Task.FromResult(new ContractEvidenceLimits(10,5_000_000,10_000_000));
  public Task<ContractPage> ListAsync(string? search,int page,string? status=null)=>throw new NotSupportedException();
  public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] bytes,string key)=>throw new NotSupportedException();
  public Task<byte[]> DownloadAsync(long id,long file)=>throw new NotSupportedException();
  public Task<string> DepositAsync(long id)=>Task.FromResult("fixture");
  public Task<string> CheckDepositAsync(long id)=>Task.FromResult("fixture");
 }
 private static async Task<ContractEditorViewModel> Loaded(Client api,string role="Admin")
 {
  var session=(IAuthenticationSession)Activator.CreateInstance(typeof(ContractEditorViewModel).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession",true)!)!;
  session.Update(new(1,"fixture",role,false){StaffWorkflowEnabled=true});
  var vm=new ContractEditorViewModel(api,session:session);await vm.LoadAsync(1);return vm;
 }
 [Fact]public void Approved_contract_allows_repair_and_explains_reapproval()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=await Loaded(api);var window=new ContractEditorWindow(vm){Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   Assert.True(((TextBox)window.FindName("IssuerNameInput")).IsEnabled);
   Assert.True(((Button)window.FindName("SaveDraftButton")).IsEnabled);
   Assert.True(((Button)window.FindName("ExportPdfButton")).IsEnabled);
   Assert.Contains("duyệt lại",vm.EditAvailability);
   await vm.ActionAsync("export");Assert.Equal("export",Assert.Single(api.Calls));
   Assert.Equal("PENDING_CONFIRMATION",vm.Detail!.Contract.Status);Assert.Single(vm.ExportedFiles);Assert.False(vm.CanExport);Assert.Contains("đã được tạo",vm.ExportAvailability);
  }
  finally{window.Close();}
 });
 [Theory][InlineData("NOT_SUBMITTED",true,false)][InlineData("RETURNED",true,false)]
 [InlineData("PENDING_REVIEW",false,false)][InlineData("APPROVED",true,true)]
 public async Task Editing_and_exporting_use_separate_review_conditions(string review,bool editable,bool exportable)
 {
  var api=new Client{Current=Detail(review)};var vm=await Loaded(api);
  Assert.Equal(editable,vm.CanEdit);Assert.Equal(exportable,vm.CanExport);
  if(!exportable){await vm.ActionAsync("export");Assert.Empty(api.Calls);Assert.Contains("duyệt nội bộ",vm.ExportAvailability);}
 }
 [Theory][InlineData("Staff","DRAFT",true,"RESOLVED")][InlineData("Admin","DRAFT",false,"RESOLVED")]
 [InlineData("Admin","DRAFT",true,"NEEDS_REVIEW")][InlineData("Admin","ACTIVE",true,"RESOLVED")]
 public async Task Export_keeps_role_current_version_and_resolution_guards(string role,string state,bool current,string resolution)
 {
  var api=new Client{Current=Detail(state:state,current:current,resolution:resolution)};var vm=await Loaded(api,role);
  Assert.False(vm.CanExport);await vm.ActionAsync("export");Assert.Empty(api.Calls);
 }
 [Fact]public async Task Export_cannot_be_repeated_while_busy()
 {
  var gate=new TaskCompletionSource<ContractDetail>();var api=new Client{Write=()=>gate.Task};var vm=await Loaded(api);
  var exporting=vm.ActionAsync("export");Assert.True(vm.IsBusy);Assert.False(vm.CanExport);
  await vm.ActionAsync("export");Assert.Single(api.Calls);
  gate.SetResult(Detail(state:"PENDING_CONFIRMATION"));await exporting;Assert.False(vm.CanExport);
 }
}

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
