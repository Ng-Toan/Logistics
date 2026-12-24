using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Settings;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Settings;
using Logistics.Contracts.Contracts;
using System.Net;

namespace Logistics.Admin.Wpf.Tests;

public sealed class SystemSettingsUiTests
{
    private sealed class ContractEditorFixtureApi : IContractApiClient {
        public Task<ContractPage> ListAsync(string? s,int p,string? status=null)=>throw new NotSupportedException();
        public Task<ContractDetail> ReadAsync(long id)=>throw new NotSupportedException();
        public Task<ContractEvidenceLimits> LimitsAsync()=>throw new NotSupportedException();
        public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)=>throw new NotSupportedException();
        public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] bytes,string key)=>throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(long id,long fileId)=>throw new NotSupportedException();
        public Task<string> DepositAsync(long id)=>throw new NotSupportedException();
        public Task<string> CheckDepositAsync(long id)=>throw new NotSupportedException();
    }
    private sealed class Api : ISystemSettingsApiClient {
        public SystemSettingsResponse Saved=new(new(){CompanyName="Công ty mẫu",CompanyAddress="Địa chỉ mẫu",DefaultQuotationValidityDays=14},1,null);
        public int Writes,Previews;public bool Conflict;public SystemSettingsData? PreviewInput;public bool PreviewContract;
        public Task<SystemSettingsResponse> ReadAsync(CancellationToken ct=default)=>Task.FromResult(Saved);
        public Task<SystemSettingsResponse> UpdateAsync(UpdateSystemSettingsRequest input,CancellationToken ct=default) {
            Writes++;if(Conflict)throw new SystemSettingsApiException("Cấu hình đã thay đổi. Tải lại trước khi lưu.",statusCode:HttpStatusCode.Conflict);
            Saved=new(input.Values,Saved.Version+1,DateTimeOffset.UtcNow);return Task.FromResult(Saved);
        }
        public Task<SystemInfoResponse> InfoAsync(CancellationToken ct=default)=>Task.FromResult(new SystemInfoResponse([new("Hạn cọc","48 giờ")],[new("SMTP Email","Đã cấu hình")]));
        public Task<DocumentDefaults> DefaultsAsync(CancellationToken ct=default)=>Task.FromResult(new DocumentDefaults("Công ty mẫu","Địa chỉ mẫu","1234567890","0901234567","contact@company.vn","Người đại diện","Giám đốc","Điều khoản mẫu đã được kiểm tra",14,45));
        public Task<SettingsPreviewFile> PreviewAsync(SystemSettingsData values,bool contract,CancellationToken ct=default) {
            Previews++;PreviewInput=values;PreviewContract=contract;return Task.FromResult(new SettingsPreviewFile([1,2,3],contract?".pdf":".html"));
        }
    }
    private sealed class PreviewLauncher:ISettingsPreviewLauncher {
        public int Opens;public string? Extension;
        public Task OpenAsync(SettingsPreviewFile file,CancellationToken ct){Opens++;Extension=file.Extension;return Task.CompletedTask;}
    }
    private static async Task Idle() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    [Theory][InlineData(900,650)][InlineData(1280,800)]
    public void FourTabsLoadValidateSaveAndKeepReadOnlyInfo(int width,int height)=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api();var view=new SettingsView(api);var window=new Window {Content=view,Width=width,Height=height,ShowInTaskbar=false,ShowActivated=false};
        try {
            window.Show();await Idle();window.UpdateLayout();
            var tabs=(TabControl)view.FindName("Tabs");Assert.Equal(4,tabs.Items.Count);
            Assert.Same(view.FindResource("WorkspaceTabControl"),tabs.Style);
            var name=(TextBox)view.FindName("CompanyName");Assert.Equal("Công ty mẫu",name.Text);
            var save=(Button)view.FindName("SaveButton");Assert.False(save.IsEnabled);
            Assert.Same(view.FindResource("WorkspacePrimaryButton"),save.Style);
            name.Text="123123";Assert.False(save.IsEnabled);Click(save);await Idle();Assert.Equal(0,api.Writes);
            name.Text="Công ty đã sửa";
            ((TextBox)view.FindName("GpsUpdateIntervalSeconds")).Text="60";Click(save);await Idle();Assert.Equal(0,api.Writes);
            ((TextBox)view.FindName("GpsStaleSeconds")).Text="180";Click(save);await Idle();Assert.Equal(1,api.Writes);Assert.Equal("Công ty đã sửa",api.Saved.Values.CompanyName);
            Assert.Contains("Đã lưu",((TextBlock)view.FindName("Feedback")).Text);
            Assert.False(save.IsEnabled);
            tabs.SelectedIndex=3;await Idle();Assert.False(save.IsEnabled);Assert.True(((Button)view.FindName("ReloadButton")).IsEnabled);
            Assert.Equal(Visibility.Collapsed,save.Visibility);Assert.Equal(Visibility.Collapsed,((Button)view.FindName("ResetButton")).Visibility);
            var reload=(Button)view.FindName("ReloadButton");Assert.True(reload.ActualHeight>=42);Assert.True(reload.TranslatePoint(new Point(0,reload.ActualHeight),view).Y<=view.ActualHeight+1);
            tabs.SelectedIndex=1;await Idle();window.UpdateLayout();Assert.Equal("Chưa có thay đổi.",((TextBlock)view.FindName("Feedback")).Text);
            var image=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);image.Render(view);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
            var folder=System.IO.Path.Combine(AppContext.BaseDirectory,"..","..","..","..","..",".artifacts","log42");System.IO.Directory.CreateDirectory(folder);
            using var file=System.IO.File.Create(System.IO.Path.Combine(folder,$"settings-{width}.png"));encoder.Save(file);
            tabs.SelectedIndex=0;await Idle();window.UpdateLayout();
            var note=(TextBox)view.FindName("DefaultQuotationNote");var terms=(TextBox)view.FindName("DefaultLegalTerms");
            note.Text="Ghi chú báo giá mẫu.";terms.Text="Điều khoản mẫu dành cho hợp đồng mới.";
            window.UpdateLayout();
            foreach(var box in new[]{note,terms}) {
                var first=box.GetRectFromCharacterIndex(0);
                Assert.InRange(first.Left,4,16);Assert.InRange(first.Top,4,16);
            }
            var notePosition=note.TranslatePoint(new Point(),view);var termsPosition=terms.TranslatePoint(new Point(),view);
            Assert.True(termsPosition.Y>=notePosition.Y+note.ActualHeight);Assert.InRange(Math.Abs(termsPosition.X-notePosition.X),0,1);
            note.Text=string.Concat(Enumerable.Repeat("Ghi chú được tự xuống dòng khi hết chiều ngang. ",18));
            terms.Text=string.Concat(Enumerable.Repeat("Điều khoản mẫu được tự xuống dòng khi hết chiều ngang. ",20));window.UpdateLayout();
            Assert.True(note.LineCount>1);Assert.True(terms.LineCount>1);
            ((ScrollViewer)view.FindName("CompanyScroll")).ScrollToEnd();await Idle();window.UpdateLayout();
            foreach(var index in Enumerable.Range(0,4)) {
                tabs.SelectedIndex=index;await Idle();window.UpdateLayout();
                var shot=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);shot.Render(view);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(shot));
                using var output=System.IO.File.Create(System.IO.Path.Combine(folder,$"settings-v2-tab{index}-{width}.png"));png.Save(output);
            }
        } finally {window.Close();}
    });
    [Fact] public void CompanyDefaultsOnlyFillNewEmptyContractFields()=>TripPlanningWorkflowTests.Sta(async()=> {
        // Defaults must never overwrite an existing manual correction.
        var vm=new ContractEditorViewModel(new ContractEditorFixtureApi());
        vm.IssuerName="Tên đã nhập tay";await vm.LoadDefaultsAsync(new Api());
        Assert.Equal("Tên đã nhập tay",vm.IssuerName);Assert.Equal("Địa chỉ mẫu",vm.IssuerAddress);Assert.Equal("0901234567",vm.IssuerPhone);
    });
    [Fact] public void SaveConflictKeepsTheUncommittedInputForReview()=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api {Conflict=true};var view=new SettingsView(api);var window=new Window {Content=view,ShowInTaskbar=false,ShowActivated=false,Width=900,Height=650};
        try {window.Show();await Idle();var name=(TextBox)view.FindName("CompanyName");name.Text="Công ty chưa lưu";
            Click((Button)view.FindName("SaveButton"));await Idle();Assert.Equal("Công ty chưa lưu",name.Text);
            Assert.Contains("Tải lại",((TextBlock)view.FindName("Feedback")).Text);Assert.Equal(1,api.Saved.Version);
            Assert.False(((Button)view.FindName("SaveButton")).IsEnabled);
        }finally{window.Close();}
    });
    [Theory][InlineData("CompanyName","A")][InlineData("CompanyAddress","Abcd")][InlineData("CompanyAddress","12345")]
    [InlineData("CompanyTaxCode","123456789")][InlineData("CompanyPhone","123123")][InlineData("CompanyEmail","abc@@mail.com")]
    [InlineData("CompanyEmail","b@gmail.com")][InlineData("CompanyEmail","123@gmail.com")][InlineData("CompanyEmail","abcd@company.vn")]
    [InlineData("IssuerRepresentative","123")][InlineData("IssuerTitle","123")][InlineData("DefaultLegalTerms","Điều khoản ngắn")]
    [InlineData("DefaultQuotationValidityDays","91")][InlineData("GpsUpdateIntervalSeconds","9")][InlineData("GpsStaleSeconds","601")]
    [InlineData("GpsRetentionHours","23")][InlineData("GpsProximityMeters","501")][InlineData("AdminAutoRefreshSeconds","14")]
    [InlineData("DefaultDepositPercentage","30.001")][InlineData("DefaultDepositPercentage","1,000")][InlineData("DefaultDepositPercentage","100")]
    [InlineData("MaxFailedLoginAttempts","2")][InlineData("LockoutMinutes","121")][InlineData("TemporaryPasswordHours","0")][InlineData("CustomerEmailVerificationHours","169")]
    [InlineData("GpsUpdateIntervalSeconds","abc")][InlineData("GpsRetentionHours","1.5")]
    public void InvalidFieldsImmediatelyDisableSaveAndPreview(string field,string invalid)=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api();var view=new SettingsView(api);var window=new Window {Content=view,ShowInTaskbar=false,ShowActivated=false,Width=1000,Height=700};
        try {window.Show();await Idle();((TextBox)view.FindName(field)).Text=invalid;
            Assert.False(((Button)view.FindName("SaveButton")).IsEnabled);Assert.False(((Button)view.FindName("PreviewQuotationButton")).IsEnabled);
            Assert.Contains("đánh dấu",((TextBlock)view.FindName("Feedback")).Text);Assert.Equal(0,api.Writes);
        }finally{window.Close();}
    });
    [Fact] public void ResetOnlyChangesTheSelectedTabAndDoesNotSaveUntilConfirmed()=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api();var view=new SettingsView(api,_=>true);var window=new Window {Content=view,ShowInTaskbar=false,ShowActivated=false,Width=1000,Height=700};
        try {window.Show();await Idle();((TextBox)view.FindName("CompanyName")).Text="Công ty giữ nguyên";
            var tabs=(TabControl)view.FindName("Tabs");tabs.SelectedIndex=1;await Idle();((TextBox)view.FindName("GpsRetentionHours")).Text="48";
            Click((Button)view.FindName("ResetButton"));Assert.Equal("24",((TextBox)view.FindName("GpsRetentionHours")).Text);
            Assert.Equal("Công ty giữ nguyên",((TextBox)view.FindName("CompanyName")).Text);Assert.Equal(0,api.Writes);
            Click((Button)view.FindName("SaveButton"));await Idle();Assert.Equal(1,api.Writes);Assert.Equal("Công ty giữ nguyên",api.Saved.Values.CompanyName);
        }finally{window.Close();}
    });
    [Theory][InlineData(false)][InlineData(true)]
    public void PreviewUsesUnsavedInputAndNeverWritesSettings(bool contract)=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api();var launcher=new PreviewLauncher();var view=new SettingsView(api,launcher:launcher);
        var window=new Window {Content=view,ShowInTaskbar=false,ShowActivated=false,Width=1000,Height=700};
        try {window.Show();await Idle();((TextBox)view.FindName("CompanyName")).Text="Công ty xem thử";
            Click((Button)view.FindName(contract?"PreviewContractButton":"PreviewQuotationButton"));await Idle();
            Assert.Equal(1,api.Previews);Assert.Equal("Công ty xem thử",api.PreviewInput!.CompanyName);Assert.Equal(contract,api.PreviewContract);
            Assert.Equal(1,launcher.Opens);Assert.Equal(contract?".pdf":".html",launcher.Extension);Assert.Equal(0,api.Writes);
            Assert.True(((Button)view.FindName("SaveButton")).IsEnabled);Assert.Equal("Công ty mẫu",api.Saved.Values.CompanyName);
        }finally{window.Close();}
    });
    [Fact] public void CancelResetAndReloadPreserveTheDraftAndVietnameseDecimalCanSave()=>TripPlanningWorkflowTests.Sta(async()=> {
        var api=new Api();var view=new SettingsView(api,_=>false);var window=new Window {Content=view,ShowInTaskbar=false,ShowActivated=false,Width=1000,Height=700};
        try {window.Show();await Idle();((TextBox)view.FindName("CompanyName")).Text="Tên đang nhập";
            Click((Button)view.FindName("ResetButton"));Click((Button)view.FindName("ReloadButton"));await Idle();
            Assert.Equal("Tên đang nhập",((TextBox)view.FindName("CompanyName")).Text);
            ((TextBox)view.FindName("DefaultDepositPercentage")).Text="25,25";Click((Button)view.FindName("SaveButton"));await Idle();
            Assert.Equal(25.25m,api.Saved.Values.DefaultDepositPercentage);
        }finally{window.Close();}
    });
}
