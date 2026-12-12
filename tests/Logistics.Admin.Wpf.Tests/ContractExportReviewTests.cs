using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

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
 [Fact]public void Approved_contract_locks_fields_and_save_but_enables_export_button()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=await Loaded(api);var window=new ContractEditorWindow(vm){Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   Assert.False(((TextBox)window.FindName("IssuerNameInput")).IsEnabled);
   Assert.False(((Button)window.FindName("SaveDraftButton")).IsEnabled);
   Assert.True(((Button)window.FindName("ExportPdfButton")).IsEnabled);
   await vm.SaveAsync();Assert.Empty(api.Calls);Assert.Equal("APPROVED",vm.Detail!.Contract.InternalReview!.Status);
   await vm.ActionAsync("export");Assert.Equal("export",Assert.Single(api.Calls));
   Assert.Equal("PENDING_CONFIRMATION",vm.Detail!.Contract.Status);Assert.Single(vm.ExportedFiles);Assert.False(vm.CanExport);Assert.Contains("đã được tạo",vm.ExportAvailability);
  }
  finally{window.Close();}
 });
 [Theory][InlineData("NOT_SUBMITTED",true,false)][InlineData("RETURNED",true,false)]
 [InlineData("PENDING_REVIEW",false,false)][InlineData("APPROVED",false,true)]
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
