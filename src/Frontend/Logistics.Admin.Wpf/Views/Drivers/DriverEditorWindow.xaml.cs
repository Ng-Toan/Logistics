using System.Globalization;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Views.Drivers;

public partial class DriverEditorWindow : Window
{
 private readonly DriverDetailResponse? _driver;
 private readonly TimeProvider _clock;
 private readonly Func<DriverEditorWindow, Task<bool>>? _submitAsync;
 private readonly HashSet<string> _touched=[];
 private bool _validateAll;
 private bool _isSaving;
 public bool OutcomeUnknown { get; private set; }
 public DriverEditorWindow(IReadOnlyList<VehicleTypeOptionResponse> vehicleTypes,DriverDetailResponse? driver,TimeProvider? clock=null,Func<DriverEditorWindow,Task<bool>>? submitAsync=null)
 {
  InitializeComponent();_driver=driver;_clock=clock??TimeProvider.System;_submitAsync=submitAsync;
  Closing += (_, e) => e.Cancel = _isSaving;
  var available=Math.Max(300,SystemParameters.WorkArea.Height-24);MinHeight=Math.Min(MinHeight,available);MaxHeight=available;
  VehicleTypeBox.ItemsSource=new[]{new RequestStatusOption("",driver is null?"Chọn loại xe":"Chưa gán loại xe")}.Concat(vehicleTypes.Select(t=>new RequestStatusOption(t.Id.ToString(CultureInfo.InvariantCulture),t.Name))).ToArray();
  VehicleTypeBox.SelectedValue=driver?.VehicleTypeId?.ToString(CultureInfo.InvariantCulture)??"";
  EmploymentBox.ItemsSource=new RequestStatusOption[]{new("ACTIVE","Đang làm"),new("ON_LEAVE","Tạm nghỉ"),new("TERMINATED","Đã nghỉ việc")};
  EmploymentBox.SelectedValue=driver?.EmploymentStatus??"ACTIVE";
  if(driver is null)
  {
   VehicleTypeLabel.Text="Loại xe *";
   EmploymentPanel.Visibility=Visibility.Collapsed;
   LicenseExpiryBox.DisplayDateStart=DriverProfileValidation.Today(_clock).ToDateTime(TimeOnly.MinValue);
   EmailBox.TextChanged+=(_,_)=>UsernameBox.Text=EmailBox.Text.Trim();GenerateTemporaryPassword();
  }
  else
  {
   HeaderText.Text=$"Cập nhật {driver.DriverCode}";SaveDriverButton.Content="Lưu thay đổi";SaveDriverButton.Tag="Save24";
   UsernameLabel.Text="Tên đăng nhập (giữ nguyên khi sửa email)";PasswordPanel.Visibility=Visibility.Collapsed;
   UsernameBox.Text=driver.Username;FullNameBox.Text=driver.FullName;PhoneBox.Text=driver.Phone;EmailBox.Text=driver.Email??"";
   LicenseBox.Text=driver.LicenseNumber;LicenseExpiryBox.SelectedDate=driver.LicenseExpiresAt.ToDateTime(TimeOnly.MinValue);
  }
  FullNameBox.TextChanged+=(_,_)=>Changed("FullName");PhoneBox.TextChanged+=(_,_)=>Changed("Phone");
  EmailBox.TextChanged+=(_,_)=>Changed("Email");LicenseBox.TextChanged+=(_,_)=>Changed("LicenseNumber");
  LicenseExpiryBox.SelectedDateChanged+=(_,_)=>Changed("LicenseExpiresAt");
  LicenseExpiryBox.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler((_,_)=>Changed("LicenseExpiresAt")));
  VehicleTypeBox.SelectionChanged+=(_,_)=>Changed("VehicleTypeId");
 }
 public string TemporaryPassword => CreateRequest?.TemporaryPassword ?? PasswordBox.Text;
 public CreateDriverRequest? CreateRequest{get;private set;}
 public UpdateDriverRequest? UpdateRequest{get;private set;}
 private void GeneratePassword_Click(object sender, RoutedEventArgs e)
 {
  if (_isSaving || OutcomeUnknown) return;
  GenerateTemporaryPassword();
 }
 private void GenerateTemporaryPassword()
 {
  const string alphabet="ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@$%";
  PasswordBox.Text=string.Concat(Enumerable.Range(0,20).Select(_=>alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]));
 }
 private void Changed(string field){_touched.Add(field);RefreshErrors();}
 private long? SelectedVehicleTypeId()=>long.TryParse(VehicleTypeBox.SelectedValue as string,out var id)?id:null;
 private bool ReadExpiry(out DateOnly expiry)=>DateOnly.TryParseExact(LicenseExpiryBox.Text.Trim(),["d/M/yyyy","dd/MM/yyyy","yyyy-MM-dd"],CultureInfo.GetCultureInfo("vi-VN"),DateTimeStyles.None,out expiry);
 private Dictionary<string,string[]> Errors()
 {
  var errors=DriverProfileValidation.Validate(FullNameBox.Text,PhoneBox.Text,EmailBox.Text,LicenseBox.Text,_driver is null).ToDictionary(p=>p.Key,p=>p.Value);
  if(_driver is null&&DriverProfileValidation.NewDriverVehicleError(SelectedVehicleTypeId()) is {} vehicleError)errors["VehicleTypeId"]=[vehicleError];
  if(!ReadExpiry(out var expiry))errors["LicenseExpiresAt"]=[string.IsNullOrWhiteSpace(LicenseExpiryBox.Text)?"Vui lòng chọn ngày hết hạn giấy phép lái xe.":"Ngày hết hạn cần là ngày hợp lệ, dạng dd/MM/yyyy."];
  else if(DriverProfileValidation.ExpiryError(expiry,DriverProfileValidation.Today(_clock),_driver?.LicenseExpiresAt) is {} message)errors["LicenseExpiresAt"]=[message];
  if(_driver is null&&PasswordBox.Text.Length is <12 or >128)errors["TemporaryPassword"]=["Mật khẩu tạm cần từ 12 đến 128 ký tự."];
  return errors;
 }
 private void RefreshErrors()
 {
  var errors=Errors();
  foreach(var pair in new (string Field,TextBlock Text)[]{("FullName",FullNameError),("Phone",PhoneError),("Email",EmailError),("LicenseNumber",LicenseError),("LicenseExpiresAt",LicenseExpiryError),("TemporaryPassword",PasswordError),("VehicleTypeId",VehicleTypeError)})
   pair.Text.Text=(_validateAll||_touched.Contains(pair.Field))&&errors.TryGetValue(pair.Field,out var messages)?string.Join("\n",messages):"";
  if(errors.Count==0)ValidationText.Text="";
 }
 private async void Save_Click(object sender,RoutedEventArgs e)
 {
  if(_isSaving || OutcomeUnknown)return;
  _validateAll=true;RefreshErrors();if(Errors().Count>0){ValidationText.Text="Vui lòng kiểm tra các ô được đánh dấu.";return;}
  ReadExpiry(out var expiry);
  var vehicleId=SelectedVehicleTypeId();
  if(_driver is null)CreateRequest=new(){TemporaryPassword=PasswordBox.Text,FullName=FullNameBox.Text.Trim(),Phone=DriverProfileValidation.NormalizePhone(PhoneBox.Text),Email=EmailBox.Text.Trim(),LicenseNumber=LicenseBox.Text.Trim(),LicenseExpiresAt=expiry,VehicleTypeId=vehicleId,HiredAt=DriverProfileValidation.Today(_clock)};
  else UpdateRequest=new(){FullName=FullNameBox.Text.Trim(),Phone=DriverProfileValidation.NormalizePhone(PhoneBox.Text),Email=EmailBox.Text.Trim(),LicenseNumber=LicenseBox.Text.Trim(),LicenseExpiresAt=expiry,VehicleTypeId=vehicleId,EmploymentStatus=EmploymentBox.SelectedValue as string??"ACTIVE",HiredAt=_driver.HiredAt};
  if(_submitAsync is null)
  {
   DialogResult=true;
   return;
  }

  _isSaving=true;
  SaveDriverButton.IsEnabled=false;
  if (GeneratePasswordButton is not null)
   GeneratePasswordButton.IsEnabled=false;
  try
  {
   if(await _submitAsync(this))
   {
    _isSaving=false;
    DialogResult=true;
   }
  }
  catch(Logistics.Admin.Wpf.Services.AuthenticationApiException ex)
  {
   if(ex.OutcomeUnknown)
   {
    OutcomeUnknown=true;
    ValidationText.Text=ex.Message+" Vui lòng đóng cửa sổ và bấm Làm mới để đối chiếu trước khi lưu tiếp.";
   }
   else
   {
    ValidationText.Text=ex.Message;
   }
  }
  catch(Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
  {
   OutcomeUnknown=true;
   ValidationText.Text="Chưa xác định được kết quả lưu tài xế. Vui lòng đóng cửa sổ và bấm Làm mới để đối chiếu.";
  }
  finally
  {
   _isSaving=false;
   SaveDriverButton.IsEnabled=!OutcomeUnknown;
   if (GeneratePasswordButton is not null)
    GeneratePasswordButton.IsEnabled=!OutcomeUnknown;
  }
 }
}
