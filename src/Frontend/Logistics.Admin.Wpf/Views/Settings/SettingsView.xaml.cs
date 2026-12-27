using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Maps;
using Logistics.Contracts.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace Logistics.Admin.Wpf.Views.Settings;

public partial class SettingsView : UserControl
{
    private readonly ISystemSettingsApiClient? _api;
    private readonly ISettingsPreviewLauncher _launcher;
    private readonly Func<string,bool> _confirm;
    private SystemSettingsResponse? _loaded;
    private CancellationTokenSource? _lifetime;
    private CancellationToken _activeToken;
    private byte[]? _logo;
    private string? _logoType;
    private bool _applying,_busy,_dirty,_valid,_stale,_logoValid=true;
    public SettingsView():this(SystemSettingsApiClient.Current) { }
    public SettingsView(ISystemSettingsApiClient? api,Func<string,bool>? confirm=null,ISettingsPreviewLauncher? launcher=null)
    {
        InitializeComponent();_api=api;_launcher=launcher??new SettingsPreviewLauncher();
        _confirm=confirm??(text=>MessageBox.Show(Window.GetWindow(this),text,"Cấu hình hệ thống",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes);
        BuildFields();UpdateActions();
        Loaded+=async(_,_)=> {
            if(_lifetime is not null)return;
            _lifetime=new();_activeToken=_lifetime.Token;await LoadAsync(_activeToken);
        };
        Unloaded+=(_,_)=> {_activeToken=default;_lifetime?.Cancel();_lifetime?.Dispose();_lifetime=null;_busy=false;};
    }
    private bool Current(CancellationToken ct)=>ct==_activeToken&&!ct.IsCancellationRequested&&_lifetime is not null;
    private void UpdateActions()
    {
        if(SaveButton is null)return;
        var editable=Tabs.SelectedIndex!=3;
        Tabs.IsEnabled=!_busy;ReloadButton.IsEnabled=!_busy;
        SaveButton.Visibility=ResetButton.Visibility=editable?Visibility.Visible:Visibility.Collapsed;
        SaveButton.IsEnabled=editable&&!_busy&&_loaded is not null&&_dirty&&_valid&&!_stale;
        ResetButton.IsEnabled=editable&&!_busy&&_loaded is not null;
        if(_quotePreview is not null)_quotePreview.IsEnabled=_contractPreview.IsEnabled=!_busy&&_loaded is not null&&_valid;
    }
    private bool Collect(out SystemSettingsData value,out Dictionary<string,string[]> errors)
    {
        errors=[];var parseErrors=errors;
        string Text(string key)=>_fields[key].Input.Text;
        int Int(string key) {
            if(int.TryParse(Text(key).Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var n))return n;
            parseErrors[key]=["Vui lòng nhập số nguyên, không dùng dấu phân cách nghìn."];return 0;
        }
        decimal Percent() {
            var raw=Text("DefaultDepositPercentage").Trim();
            if(raw.Contains(',')&&!raw.Contains('.'))raw=raw.Replace(',','.');
            if(raw.IndexOf('.') is var separator&&separator>=0&&raw.Length-separator-1>2) {
                parseErrors["DefaultDepositPercentage"]=["Tỷ lệ cọc tối đa 2 chữ số thập phân, không dùng dấu phân cách nghìn."];return 0;
            }
            if(decimal.TryParse(raw,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var n))return n;
            parseErrors["DefaultDepositPercentage"]=["Nhập tỷ lệ phần trăm; dùng dấu chấm hoặc dấu phẩy cho phần lẻ."];return 0;
        }
        value=new() {
            CompanyName=Text("CompanyName"),CompanyAddress=Text("CompanyAddress"),CompanyTaxCode=Text("CompanyTaxCode"),CompanyPhone=Text("CompanyPhone"),CompanyEmail=Text("CompanyEmail"),
            IssuerRepresentative=Text("IssuerRepresentative"),IssuerTitle=Text("IssuerTitle"),DefaultLegalTerms=Text("DefaultLegalTerms"),DefaultQuotationNote=Text("DefaultQuotationNote"),
            DefaultQuotationValidityDays=Int("DefaultQuotationValidityDays"),GpsUpdateIntervalSeconds=Int("GpsUpdateIntervalSeconds"),GpsStaleSeconds=Int("GpsStaleSeconds"),
            GpsRetentionHours=Int("GpsRetentionHours"),GpsProximityMeters=Int("GpsProximityMeters"),AdminAutoRefreshSeconds=Int("AdminAutoRefreshSeconds"),
            DefaultDepositPercentage=Percent(),MaxFailedLoginAttempts=Int("MaxFailedLoginAttempts"),LockoutMinutes=Int("LockoutMinutes"),
            TemporaryPasswordHours=Int("TemporaryPasswordHours"),CustomerEmailVerificationHours=Int("CustomerEmailVerificationHours"),LogoBytes=_logo,LogoContentType=_logoType
        };
        foreach(var error in SystemSettingsValidation.Validate(value))errors.TryAdd(error.Key,error.Value);
        if(!_logoValid)errors["LogoBytes"]=["Logo không đọc được. Chọn ảnh khác hoặc dùng logo mặc định."];
        return errors.Count==0;
    }
    private static bool Same(SystemSettingsData a,SystemSettingsData b)=>(a with {LogoBytes=null})==(b with {LogoBytes=null})
        && (a.LogoBytes??[]).AsSpan().SequenceEqual(b.LogoBytes??[]);
    private void DraftChanged()
    {
        if(_applying||_loaded is null)return;
        _valid=Collect(out var input,out var errors);RenderErrors(errors);
        _dirty=!_valid||!Same(SystemSettingsValidation.Normalize(input),SystemSettingsValidation.Normalize(_loaded.Values));
        Feedback.Foreground=Brush("#64748B");
        Feedback.Text=_stale?"Cấu hình đã thay đổi. Tải lại trước khi lưu.":!_valid?"Kiểm tra các trường được đánh dấu trong các tab.":_dirty?"Có thay đổi chưa lưu.":"Chưa có thay đổi.";
        UpdateActions();
    }
    private void RenderErrors(IReadOnlyDictionary<string,string[]> errors)
    {
        foreach(var field in _fields) {
            var message=errors.GetValueOrDefault(field.Key);
            field.Value.Error.Text=message is null?"":string.Join(" ",message);
            field.Value.Error.Visibility=message is null?Visibility.Collapsed:Visibility.Visible;
            field.Value.Input.BorderBrush=Brush(message is null?"#CBD8E8":"#D92D20");
        }
        for(var tab=0;tab<3;tab++) {
            var invalid=_fields.Any(f=>f.Value.Tab==tab&&errors.ContainsKey(f.Key))||(tab==0&&errors.ContainsKey("LogoBytes"));
            var item=(TabItem)Tabs.Items[tab];
            item.ToolTip=invalid?"Tab có trường chưa hợp lệ":null;
            item.Header=new[]{"Công ty & chứng từ","GPS & theo dõi","Thương mại & tài khoản"}[tab]+(invalid?" •":"");
        }
        if(errors.TryGetValue("LogoBytes",out var logo))_logoInfo.Text=string.Join(" ",logo);
    }
    private void Apply(SystemSettingsResponse data)
    {
        _applying=true;
        try {
            foreach(var property in typeof(SystemSettingsData).GetProperties())if(_fields.TryGetValue(property.Name,out var field))
                field.Input.Text=Convert.ToString(property.GetValue(data.Values),CultureInfo.InvariantCulture)??"";
            _logo=data.Values.LogoBytes;_logoType=data.Values.LogoContentType;_logoValid=true;_loaded=data;_stale=false;
            ShowLogo();_valid=Collect(out _,out var errors);RenderErrors(errors);_dirty=false;
            VersionText.Text=$"Phiên bản {data.Version} · "+(data.UpdatedAt?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm")??"Chưa cập nhật");
        }finally{_applying=false;}
        UpdateActions();
    }
    private async Task LoadAsync(CancellationToken ct)
    {
        if(_busy)return;_busy=true;UpdateActions();Feedback.Text="Đang tải cấu hình…";
        try {
            if(_api is null)throw new SystemSettingsApiException("Chưa có kết nối API cấu hình.");
            var data=await _api.ReadAsync(ct);if(!Current(ct))return;
            Apply(data);Feedback.Text=_valid?"Chưa có thay đổi.":"Kiểm tra các trường được đánh dấu trong các tab.";
            try {var info=await _api.InfoAsync(ct);if(Current(ct))ShowInfo(info);}
            catch(SystemSettingsApiException) {if(Current(ct)){InfoFields.Children.Clear();InfoFields.Children.Add(Hint("Chưa tải được thông tin hệ thống. Bấm Tải lại để thử lại."));}}
        }catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(SystemSettingsApiException e) {if(Current(ct))Feedback.Text=e.Message;}
        finally {if(Current(ct)){_busy=false;UpdateActions();}}
    }
    private void MapTest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = App.Services.GetRequiredService<MapTestWindow>();
            window.Owner = Window.GetWindow(this);
            window.Show();
        }
        catch (InvalidOperationException)
        {
            MessageBox.Show(Window.GetWindow(this), "Không mở được Map Test. Kiểm tra cấu hình bản đồ.",
                "Map Test", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Reload_Click(object sender,RoutedEventArgs e)
    {
        if(_dirty&&!_confirm("Tải lại sẽ bỏ các thay đổi chưa lưu ở cả ba tab. Tiếp tục?"))return;
        if(_lifetime is not null)await LoadAsync(_activeToken);
    }
    private void Reset_Click(object sender,RoutedEventArgs e)
    {
        if(_busy||_loaded is null||Tabs.SelectedIndex==3)return;
        if(!_confirm("Khôi phục mặc định cho tab đang mở? Các tab khác giữ nguyên. Bạn cần bấm Lưu thay đổi để áp dụng."))return;
        var defaults=new SystemSettingsData();_applying=true;
        try {
            foreach(var p in typeof(SystemSettingsData).GetProperties())if(_fields.TryGetValue(p.Name,out var field)&&field.Tab==Tabs.SelectedIndex)
                field.Input.Text=Convert.ToString(p.GetValue(defaults),CultureInfo.InvariantCulture)??"";
            if(Tabs.SelectedIndex==0){_logo=null;_logoType=null;_logoValid=true;ShowLogo();}
        }finally{_applying=false;}
        DraftChanged();if(_valid&&!_stale)Feedback.Text="Đã đặt lại tab này. Bấm Lưu thay đổi để áp dụng.";
    }
    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(_busy||_loaded is null||_api is null||!_dirty||_stale||Tabs.SelectedIndex==3||_lifetime is null)return;
        if(!Collect(out var value,out var errors)){RenderErrors(errors);_valid=false;UpdateActions();return;}
        var ct=_activeToken;_busy=true;UpdateActions();Feedback.Text="Đang lưu thay đổi…";
        try {
            var saved=await _api.UpdateAsync(new(value,_loaded.Version),ct);if(!Current(ct))return;
            Apply(saved);Feedback.Text="Đã lưu thay đổi. Các dịch vụ cập nhật trong tối đa 30 giây.";
        }catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(SystemSettingsApiException ex)
        {
            if (Current(ct))
            {
                Feedback.Text = ex.Message;
                RenderErrors(ex.Errors);
                if (ex.Errors.Count > 0)
                {
                    _valid = false;
                }
                if (ex.StatusCode is null or HttpStatusCode.Conflict || (int)ex.StatusCode >= 500)
                {
                    _stale = true;
                }
            }
        }
        finally {if(Current(ct)){_busy=false;UpdateActions();}}
    }
    private async void PreviewQuotation_Click(object sender,RoutedEventArgs e)=>await PreviewAsync(false);
    private async void PreviewContract_Click(object sender,RoutedEventArgs e)=>await PreviewAsync(true);
    private async Task PreviewAsync(bool contract)
    {
        if(_busy||_loaded is null||_api is null||_lifetime is null)return;
        if(!Collect(out var value,out var errors)){RenderErrors(errors);_valid=false;UpdateActions();return;}
        var ct=_activeToken;_busy=true;UpdateActions();Feedback.Text="Đang tạo bản xem trước…";
        try {
            var preview=await _api.PreviewAsync(value,contract,ct);if(!Current(ct))return;
            await _launcher.OpenAsync(preview,ct);if(Current(ct))Feedback.Text="Đã mở bản xem trước. Cấu hình chưa được lưu thêm.";
        }catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(SystemSettingsApiException ex) {if(Current(ct)){Feedback.Text=ex.Message;RenderErrors(ex.Errors);if(ex.Errors.Count>0)_valid=false;}}
        catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {if(Current(ct))Feedback.Text="Không mở được trình xem mặc định. Hãy kiểm tra ứng dụng đọc PDF/HTML trên máy.";}
        finally {if(Current(ct)){_busy=false;UpdateActions();}}
    }
    private void Logo_Click(object sender,RoutedEventArgs e)
    {
        var picker=new OpenFileDialog {Filter="Ảnh PNG/JPG|*.png;*.jpg;*.jpeg",Multiselect=false};
        if(picker.ShowDialog()!=true)return;
        try {
            if(new System.IO.FileInfo(picker.FileName).Length>SystemSettingsValidation.MaxLogoBytes)throw new ArgumentException();
            var bytes=System.IO.File.ReadAllBytes(picker.FileName);
            var type=bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10})?"image/png":"image/jpeg";
            if(SystemSettingsValidation.Validate(new(){LogoBytes=bytes,LogoContentType=type}).ContainsKey("LogoBytes"))throw new ArgumentException();
            using var stream=new System.IO.MemoryStream(bytes);
            var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);var frame=decoder.Frames[0];
            if(frame.PixelWidth is <1 or >4096||frame.PixelHeight is <1 or >4096||(long)frame.PixelWidth*frame.PixelHeight>16_000_000)throw new ArgumentException();
            // Decode completely before replacing the previous draft logo.
            stream.Position=0;var candidate=new BitmapImage();candidate.BeginInit();candidate.CacheOption=BitmapCacheOption.OnLoad;candidate.StreamSource=stream;candidate.EndInit();candidate.Freeze();
            _logo=bytes;_logoType=type;_logoValid=true;_preview.Source=candidate;_logoInfo.Text=$"Logo đã chọn · {bytes.Length:N0} byte";DraftChanged();
        }catch(Exception ex) when(ex is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException) {Feedback.Text="Logo phải là PNG/JPG hợp lệ, tối đa 512 KB và 4096 px mỗi chiều. Logo trước đó được giữ lại.";}
    }
    private void ShowLogo()
    {
        _logoInfo.Text=_logo is null?"Đang dùng logo mặc định.":$"Logo đã chọn · {_logo.Length:N0} byte";
        try {
            var image=new BitmapImage();image.BeginInit();image.CacheOption=BitmapCacheOption.OnLoad;
            using var stream=_logo is null?null:new System.IO.MemoryStream(_logo);
            if(stream is null)image.UriSource=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/Resources/settings-default-logo.png");else image.StreamSource=stream;
            image.EndInit();image.Freeze();_preview.Source=image;
        }catch(Exception ex) when(ex is System.IO.IOException or NotSupportedException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException) {_preview.Source=null;_logoValid=false;_logoInfo.Text="Không đọc được logo. Chọn ảnh khác hoặc dùng mặc định.";}
    }
    private void Tab_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ReferenceEquals(e.Source,Tabs))return;
        UpdateActions();if(Feedback is null||_busy)return;
        if(Tabs.SelectedIndex==3)Feedback.Text=_dirty?"Chỉ đọc · Có thay đổi chưa lưu ở tab khác.":"Chỉ đọc";
        else if(Feedback.Text.StartsWith("Chỉ đọc",StringComparison.Ordinal))Feedback.Text=_stale?"Cấu hình đã thay đổi. Tải lại trước khi lưu.":!_valid?"Kiểm tra các trường được đánh dấu trong các tab.":_dirty?"Có thay đổi chưa lưu.":"Chưa có thay đổi.";
    }
}
