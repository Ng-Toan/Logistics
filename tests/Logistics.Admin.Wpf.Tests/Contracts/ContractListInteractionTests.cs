using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class ContractListInteractionTests
{
 private sealed class Client : IContractApiClient
 {
  public List<(string? Search,int Page,string? Status)> Queries=[];
  public Func<string?,int,string?,Task<ContractPage>> Read=(search,page,status)=>Task.FromResult(new ContractPage(Rows(),60,page,25));
  public Task<ContractPage> ListAsync(string? search,int page,string? status=null){Queries.Add((search,page,status));return Read(search,page,status);}
  public Task<ContractDetail> ReadAsync(long id)=>throw new NotSupportedException();
  public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)=>throw new NotSupportedException();
  public Task<ContractEvidenceLimits> LimitsAsync()=>throw new NotSupportedException();
  public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] bytes,string key)=>throw new NotSupportedException();
  public Task<byte[]> DownloadAsync(long id,long file)=>throw new NotSupportedException();
  public Task<string> DepositAsync(long id)=>throw new NotSupportedException();
  public Task<string> CheckDepositAsync(long id)=>throw new NotSupportedException();
 }
 private static ContractSummary[] Rows()=>ContractListViewModel.StatusOptions.Skip(1).Select((option,i)=>new ContractSummary(i+1,$"CON-{i+1:000000}",i+1,$"REQ{i+1:000000}",i+1,$"QUO-{i+1:000000}","Khách mẫu",1,option.Code!,100,30,70,1,option.Code!="SUPERSEDED",null,null,null)).ToArray();
 private static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
 private static Window Host(ContractView view,int width=1280)=>new(){Content=view,Width=width,Height=850,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
 private static void Click(Button button)=>((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
 private static IEnumerable<T> Visuals<T>(DependencyObject root) where T:DependencyObject
 {
  for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
  {
   var child=VisualTreeHelper.GetChild(root,i);if(child is T value)yield return value;
   foreach(var descendant in Visuals<T>(child))yield return descendant;
  }
 }
 [Theory][InlineData(950)][InlineData(1280)][InlineData(1920)]
 public void Search_button_enter_and_clear_apply_filters_consistently(int width)=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=new ContractListViewModel(api);var view=new ContractView(vm);var window=Host(view,width);
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   var input=(FluentSearchBox)view.FindName("ContractSearchBox");var button=(Button)view.FindName("SearchContractsButton");
   Assert.False(button.IsEnabled);Assert.Equal(36,button.ActualHeight);Assert.True(input.ActualWidth>250);
   input.Text="  CON-000003  ";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();Assert.True(button.IsEnabled);
   var before=api.Queries.Count;Click(button);await Idle();Assert.Equal(before+1,api.Queries.Count);Assert.Equal("CON-000003",api.Queries[^1].Search);Assert.Equal(1,api.Queries[^1].Page);
   input.Text="Khách mẫu";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
   var key=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,0,Key.Enter){RoutedEvent=Keyboard.KeyDownEvent};
   before=api.Queries.Count;input.RaiseEvent(key);await Idle();Assert.True(key.Handled);Assert.Equal(before+1,api.Queries.Count);Assert.Equal("Khách mẫu",api.Queries[^1].Search);
   input.Text="";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();Assert.False(button.IsEnabled);Assert.Equal("",api.Queries[^1].Search);
   before = api.Queries.Count;
   input.Text = " ";
   await Idle();
   Assert.Equal(before, api.Queries.Count);
  }
  finally{window.Close();}
 });
 [Fact]public void Status_popup_is_clickable_and_new_filter_wins_over_pending_read()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=new ContractListViewModel(api);var view=new ContractView(vm);var window=Host(view);
  try
  {
   window.Show();await Idle();window.UpdateLayout();var combo=(ComboBox)view.FindName("ContractStatusFilter");
   Assert.Equal("Tất cả trạng thái",combo.Text);Assert.Equal(36,combo.ActualHeight);Assert.True(combo.ActualWidth>=230);
   var toggle=(ToggleButton)combo.Template.FindName("StatusToggle",combo);
   Assert.InRange(Math.Abs(toggle.ActualWidth-combo.ActualWidth),0,1);Assert.InRange(Math.Abs(toggle.ActualHeight-combo.ActualHeight),0,1);
   var popup=(Popup)combo.Template.FindName("PART_Popup",combo);((UIElement)popup.Child).Opacity=0;
   ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();await Idle();Assert.True(combo.IsDropDownOpen);
   var last=ContractListViewModel.StatusOptions[^1];var item=Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromItem(last));
   var scroll=(ScrollViewer)combo.Template.FindName("StatusItemsScroll",combo);scroll.ScrollToBottom();await Idle();scroll.UpdateLayout();
   Assert.InRange(scroll.ActualHeight-item.TranslatePoint(new Point(0,item.ActualHeight),scroll).Y,-1,4);
   combo.IsDropDownOpen=false;combo.SelectedValue="ACTIVE";await Idle();Assert.Equal("ACTIVE",api.Queries[^1].Status);Assert.Equal(1,api.Queries[^1].Page);
   var old=new TaskCompletionSource<ContractPage>(TaskCreationOptions.RunContinuationsAsynchronously);api.Read=(_,_,_)=>old.Task;var loading=vm.LoadAsync();Assert.True(combo.IsEnabled);
   api.Read=(_,page,status)=>Task.FromResult(new ContractPage(Rows().Where(r=>r.Status==status).ToArray(),1,page,25));
   combo.SelectedValue="REJECTED";await Idle();Assert.Equal("REJECTED",Assert.Single(vm.Items).Status);
   old.SetResult(new([],0,1,25));await loading;Assert.Equal("REJECTED",Assert.Single(vm.Items).Status);Assert.Equal("Đã từ chối",combo.Text);
   combo.SelectedValue="";await Idle();Assert.Equal("",api.Queries[^1].Status);
  }
  finally{window.Close();}
 });
 [Fact]public void Selected_row_stays_blue_when_focus_moves_to_search()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var api=new Client();var vm=new ContractListViewModel(api);var view=new ContractView(vm);var window=Host(view,1600);
  try
  {
   window.Show();await Idle();window.UpdateLayout();var grid=(DataGrid)view.FindName("ContractsGrid");
   grid.SelectedItem=vm.Items[0];grid.CurrentCell=new DataGridCellInfo(vm.Items[0],grid.Columns[0]);
   ((FluentSearchBox)view.FindName("ContractSearchBox")).Focus();await Idle();window.UpdateLayout();
   var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(vm.Items[0]));Assert.Equal("#FFBFDBFE",row.Background.ToString());
   Assert.All(Visuals<DataGridCell>(row),cell=>{Assert.Equal("#FFBFDBFE",cell.Background.ToString());Assert.Null(cell.FocusVisualStyle);});
   Assert.True(vm.CanOpenDetail);
   var badges=Visuals<Border>(grid).Where(b=>ReferenceEquals(b.Style,view.FindResource("ContractStateBadge"))).ToArray();
   Assert.Equal(vm.Items.Count,badges.Length);
   foreach(var badge in badges)
   {
    Assert.Equal(28,badge.ActualHeight);Assert.Equal(new CornerRadius(6),badge.CornerRadius);Assert.Equal(new Thickness(1),badge.BorderThickness);
    Assert.Equal(HorizontalAlignment.Center,badge.HorizontalAlignment);Assert.Equal(VerticalAlignment.Center,badge.VerticalAlignment);
    var text=Assert.IsType<TextBlock>(badge.Child);Assert.Equal(TextWrapping.NoWrap,text.TextWrapping);Assert.Equal(TextAlignment.Center,text.TextAlignment);
   }
   Assert.Equal("#FFDCFCE7",badges.Single(b=>((ContractSummary)b.DataContext).Status=="ACTIVE").Background.ToString());
   Assert.Equal("#FFFEE2E2",badges.Single(b=>((ContractSummary)b.DataContext).Status=="REJECTED").Background.ToString());
   Assert.Equal("#FFFEF3C7",badges.Single(b=>((ContractSummary)b.DataContext).Status=="PENDING_CONFIRMATION").Background.ToString());
  }
  finally{window.Close();}
 });
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Old_read_cannot_replace_new_filter_results_or_error(bool fails)
 {
  var old=new TaskCompletionSource<ContractPage>();var api=new Client{Read=(_,_,_)=>old.Task};var vm=new ContractListViewModel(api);
  var loading=vm.LoadAsync();vm.Status="ACTIVE";api.Read=(_,_,_)=>Task.FromResult(new ContractPage(Rows().Where(r=>r.Status=="ACTIVE").ToArray(),1,1,25));await vm.LoadAsync();
  if(fails)old.SetException(new InvalidOperationException("Old fixture failure"));else old.SetResult(new([],0,1,25));
  await loading;Assert.Equal("ACTIVE",Assert.Single(vm.Items).Status);Assert.Equal(1,vm.Total);Assert.DoesNotContain("thất bại",vm.Message);
 }
 [Fact]public async Task New_search_resets_paging_and_failed_filter_clears_selection()
 {
  var api=new Client();var vm=new ContractListViewModel(api);await vm.LoadAsync();await vm.LoadAsync(2);Assert.Equal(2,vm.Page);
  vm.Search="REQ000003";await vm.LoadAsync(2);Assert.Equal(1,api.Queries[^1].Page);vm.Selected=vm.Items[0];
  api.Read=(_,_,_)=>throw new InvalidOperationException("Fixture error");vm.Status="REJECTED";await vm.LoadAsync();
  Assert.Empty(vm.Items);Assert.Null(vm.Selected);Assert.Equal(0,vm.Total);Assert.False(vm.CanOpenDetail);Assert.False(vm.CanPrevious);Assert.False(vm.CanNext);
 }
}
