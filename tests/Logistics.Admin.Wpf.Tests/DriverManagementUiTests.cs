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
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class DriverManagementUiTests
{
 private static readonly VehicleTypeOptionResponse[] Types=[new(10,"LIGHT","Tải nhẹ",1500),new(20,"HEAVY","Tải nặng",5000)];
 private static DriverListItemResponse Row(long id,string name,long vehicle,string employment,string account)=>new(id,$"DRV{id:D6}",name,id==1?"0901234567":$"090000000{id}","driver@example.invalid","123456789012",DateOnly.MaxValue,employment,vehicle,"TRUCK",vehicle==10?"Tải nhẹ":"Tải nặng","driver@example.invalid",account,false,null,false);
 private sealed class Client : IDriverApiClient
 {
  public Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<DriverListItemResponse>>([Row(3,"Nguyễn Cường",20,"ON_LEAVE","ACTIVE"),Row(2,"An",20,"ACTIVE","LOCKED"),Row(1,"Bảo Anh",10,"ACTIVE","ACTIVE"),Row(4,"Đỗ Dũng",10,"TERMINATED","LOCKED")]);
  public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypesAsync(CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<VehicleTypeOptionResponse>>(Types);
  public Task<DriverDetailResponse> GetDriverAsync(long id,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverCreatedResponse> CreateAsync(CreateDriverRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverDetailResponse> UpdateAsync(long id,UpdateDriverRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverAccountActionResponse> LockAsync(long id,LockDriverAccountRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverAccountActionResponse> UnlockAsync(long id,UnlockDriverAccountRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
 }
 private static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
 // Run the routed click immediately: automation queues it and can outlive the test dialog.
 private static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
 private static IEnumerable<T> Visuals<T>(DependencyObject root) where T:DependencyObject
 {
  for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T item)yield return item;foreach(var nested in Visuals<T>(child))yield return nested;}
 }
 [Fact]public void Search_filters_and_fixed_order_work_without_column_sorting()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var view=new DriverView(new Client());var window=new Window{Content=view,Width=1500,Height=900,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();var grid=(DataGrid)view.FindName("DriverGrid");
   long[] Ids()=>grid.Items.Cast<DriverListItemResponse>().Select(d=>d.Id).ToArray();
   Assert.Equal(new long[]{4,3,2,1},Ids());Assert.False(grid.CanUserSortColumns);
   var search=(FluentSearchBox)view.FindName("SearchBox");var find=(Button)view.FindName("SearchDriverButton");Assert.False(find.IsEnabled);
   search.Text="+84901234567";await Idle();Assert.True(find.IsEnabled);Click(find);await Idle();Assert.Equal(new long[]{1},Ids());
   search.Text="Nguyễn";search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,0,Key.Enter){RoutedEvent=Keyboard.KeyDownEvent});await Idle();Assert.Equal(new long[]{3},Ids());
   search.Text="";await Idle();Assert.Equal(new long[]{4,3,2,1},Ids());Assert.False(find.IsEnabled);
   var account=(ComboBox)view.FindName("AccountFilter");var employment=(ComboBox)view.FindName("EmploymentFilter");var vehicle=(ComboBox)view.FindName("VehicleFilter");
   foreach(var filter in new[]{account,employment,vehicle})
   {
    Assert.Equal(36,filter.ActualHeight);var toggle=(ToggleButton)filter.Template.FindName("StatusToggle",filter);
    var popup=(Popup)filter.Template.FindName("PART_Popup",filter);((UIElement)popup.Child).Opacity=0;
    ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();await Idle();Assert.True(filter.IsDropDownOpen);filter.IsDropDownOpen=false;
   }
   account.SelectedValue="LOCKED";await Idle();Assert.Equal(new long[]{4,2},Ids());
   employment.SelectedValue="TERMINATED";await Idle();Assert.Equal(new long[]{4},Ids());
   vehicle.SelectedValue="20";await Idle();Assert.Empty(Ids());
   account.SelectedValue="";employment.SelectedValue="";await Idle();Assert.Equal(new long[]{3,2},Ids());
  }
  finally{window.Close();}
 });
 [Fact]public void Selected_row_and_both_status_badges_match_other_modules()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var view=new DriverView(new Client());var window=new Window{Content=view,Width=1500,Height=900,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();var grid=(DataGrid)view.FindName("DriverGrid");grid.SelectedIndex=0;
   ((FluentSearchBox)view.FindName("SearchBox")).Focus();await Idle();window.UpdateLayout();
   var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));Assert.Equal("#FFBFDBFE",row.Background.ToString());
   Assert.All(Visuals<DataGridCell>(row),cell=>{Assert.Equal("#FFBFDBFE",cell.Background.ToString());Assert.Null(cell.FocusVisualStyle);});
   foreach(var key in new[]{"DriverEmploymentBadge","DriverAccountBadge"})
   {
    var badges=Visuals<Border>(grid).Where(b=>ReferenceEquals(b.Style,view.FindResource(key))).ToArray();Assert.Equal(4,badges.Length);
    foreach(var badge in badges){Assert.Equal(28,badge.ActualHeight);Assert.Equal(new CornerRadius(6),badge.CornerRadius);Assert.Equal(new Thickness(1),badge.BorderThickness);Assert.Equal(HorizontalAlignment.Center,badge.HorizontalAlignment);Assert.Equal(TextWrapping.NoWrap,Assert.IsType<TextBlock>(badge.Child).TextWrapping);}
   }
  }
  finally{window.Close();}
 });
 private sealed class Clock : TimeProvider{public override DateTimeOffset GetUtcNow()=>DateTimeOffset.Parse("2030-01-02T03:00:00Z");}
 private static DriverDetailResponse Old()=>new(1,"DRV000001",2,"original@example.invalid","ACTIVE",false,null,"Nguyễn An","0901234567","driver@example.invalid","123456789012",new(2029,1,1),"ACTIVE",new(2025,1,1),null,10,"LIGHT","Tải nhẹ",false,DateTimeOffset.MinValue,DateTimeOffset.MinValue);
 private static void Fill(DriverEditorWindow window)
 {
  ((TextBox)window.FindName("FullNameBox")).Text="Nguyễn An";((TextBox)window.FindName("PhoneBox")).Text="+84901234567";
  ((TextBox)window.FindName("EmailBox")).Text="driver@example.invalid";((TextBox)window.FindName("LicenseBox")).Text="123456789012";
  ((DatePicker)window.FindName("LicenseExpiryBox")).SelectedDate=new DateTime(2031,1,1);
 }
 private static bool? Modal<T>(T window,Action<T> action) where T:Window
 {
  Exception? failure=null;window.Opacity=0;window.ShowInTaskbar=false;window.ShowActivated=false;
  window.Loaded+=(_,_)=>window.Dispatcher.BeginInvoke(new Action(()=>{try{action(window);}catch(Exception e){failure=e;}finally{if(window.IsVisible)window.Close();}}),DispatcherPriority.ApplicationIdle);
  var result=window.ShowDialog();if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();return result;
 }
 [Fact]public void Credentials_window_uses_shared_buttons_without_touching_clipboard()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var window=new DriverCredentialsWindow("DRV000004","synthetic@example.invalid","synthetic-password"){Opacity=0,ShowActivated=false,ShowInTaskbar=false};
  try
  {
   window.Show();await Idle();window.UpdateLayout();
   foreach(var name in new[]{"CopyUsernameButton","CopyPasswordButton","CopyBothButton"})Assert.Same(window.FindResource("WorkspaceToolbarButton"),((Button)window.FindName(name)).Style);
   Assert.Same(window.FindResource("WorkspacePrimaryButton"),((Button)window.FindName("CloseCredentialsButton")).Style);
   foreach(var name in new[]{"DriverCodeBox","UsernameBox","TemporaryPasswordBox"})Assert.True(((TextBox)window.FindName(name)).IsReadOnly);
   Assert.Equal(Visibility.Collapsed,((TextBlock)window.FindName("StatusText")).Visibility);
  }
  finally{window.Close();}
 });
 [Fact]public void Account_reason_requires_a_letter_before_confirmation()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var window=new DriverActionReasonDialog("Lý do khóa tài khoản thử nghiệm");
  Assert.True(Modal(window,w=>
  {
   var input=(TextBox)w.FindName("ReasonInput");var error=(TextBlock)w.FindName("ReasonError");var confirm=(Button)w.FindName("ConfirmReasonButton");
   Assert.False(confirm.IsEnabled);Assert.Equal(VerticalAlignment.Top,input.VerticalContentAlignment);Assert.Equal(new Thickness(10,8,10,8),input.Padding);
   input.Text="123123";Assert.False(confirm.IsEnabled);Assert.Contains("chữ cái",error.Text);
   Click(confirm);Assert.Null(w.Reason);
   input.Text="  Kiểm tra hồ sơ 2026  ";Assert.True(confirm.IsEnabled);Assert.Equal(Visibility.Collapsed,error.Visibility);
   Assert.Same(w.FindResource("WorkspacePrimaryButton"),confirm.Style);Click(confirm);
  }));
  Assert.Equal("Kiểm tra hồ sơ 2026",window.Reason);await Task.CompletedTask;
 });
 [Fact]public void New_form_validates_inline_and_normalizes_the_saved_request()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var window=new DriverEditorWindow(Types,null,new Clock());
  var result=Modal(window,w=>
  {
   w.UpdateLayout();
   var expiry=(DatePicker)w.FindName("LicenseExpiryBox");var footer=(Border)w.FindName("DriverFormFooter");
   var scroll=(ScrollViewer)w.FindName("DriverFormScroll");var card=(Border)w.FindName("DriverFormCard");
   Assert.True(w.ActualHeight<=w.MaxHeight+1);
   if(scroll.ScrollableHeight<1)
   {
    Assert.InRange(footer.TranslatePoint(new Point(0,0),w).Y-expiry.TranslatePoint(new Point(0,expiry.ActualHeight),w).Y,0,70);
    Assert.InRange(scroll.ActualHeight-card.ActualHeight,0,25);
   }
   Fill(w);((TextBox)w.FindName("FullNameBox")).Text="123123";((TextBox)w.FindName("EmailBox")).Text="a@gmail.com";
   Click((Button)w.FindName("SaveDriverButton"));Assert.Null(w.CreateRequest);Assert.Contains("chữ cái",((TextBlock)w.FindName("FullNameError")).Text);Assert.Contains("5 ký tự",((TextBlock)w.FindName("EmailError")).Text);
   ((TextBox)w.FindName("FullNameBox")).Text="Nguyễn An";((TextBox)w.FindName("EmailBox")).Text="driver@example.invalid";
   Assert.Empty(((TextBlock)w.FindName("FullNameError")).Text);Assert.Same(w.FindResource("WorkspacePrimaryButton"),((Button)w.FindName("SaveDriverButton")).Style);
   Click((Button)w.FindName("SaveDriverButton"));Assert.Null(w.CreateRequest);
   Assert.Contains("chọn loại xe",((TextBlock)w.FindName("VehicleTypeError")).Text);
   ((ComboBox)w.FindName("VehicleTypeBox")).SelectedValue="10";
   Assert.Empty(((TextBlock)w.FindName("VehicleTypeError")).Text);
   Click((Button)w.FindName("SaveDriverButton"));
  });
  Assert.True(result);Assert.NotNull(window.CreateRequest);Assert.Equal(10,window.CreateRequest.VehicleTypeId);Assert.Equal("0901234567",window.CreateRequest.Phone);Assert.Equal(new DateOnly(2031,1,1),window.CreateRequest.LicenseExpiresAt);await Task.CompletedTask;
 });
 [Fact]public void Editing_keeps_unchanged_expired_license_and_original_username()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var old=Old();var window=new DriverEditorWindow(Types,old,new Clock());
  Assert.True(Modal(window,w=>
  {
   ((TextBox)w.FindName("EmailBox")).Text="changed@example.invalid";Assert.Equal(old.Username,((TextBox)w.FindName("UsernameBox")).Text);
   Click((Button)w.FindName("SaveDriverButton"));
  }));
  Assert.Equal(old.LicenseExpiresAt,window.UpdateRequest!.LicenseExpiresAt);Assert.Equal("changed@example.invalid",window.UpdateRequest.Email);await Task.CompletedTask;
 });
 [Fact]public void Editing_rejects_a_different_expired_date()=>TripPlanningWorkflowTests.Sta(async()=>
 {
  var window=new DriverEditorWindow(Types,Old(),new Clock());
  Modal(window,w=>{((DatePicker)w.FindName("LicenseExpiryBox")).SelectedDate=new DateTime(2029,2,1);Click((Button)w.FindName("SaveDriverButton"));Assert.Null(w.UpdateRequest);Assert.Contains("hôm nay",((TextBlock)w.FindName("LicenseExpiryError")).Text);});
  await Task.CompletedTask;
 });
}
