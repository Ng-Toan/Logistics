using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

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
