using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

internal sealed class RedeliveryRecordsPanel:UserControl
{
    private readonly ITripApiClient api;
    private readonly Action<RedeliverySaved,RedeliveryRecord> open;
    private readonly DataGrid grid=new(){Name="RedeliveryRecordsGrid",AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,SelectionMode=DataGridSelectionMode.Single};
    private readonly TextBox search=new(){Name="RedeliveryRecordsSearch",MinWidth=240};
    private sealed record StatusChoice(string Code,string Label);
    private readonly ComboBox status=new(){DisplayMemberPath="Label",SelectedValuePath="Code",ItemsSource=new[]{"","Draft","ReadyForDispatch","Dispatched","InProgress","Completed","Closed","Cancelled"}.Select(code=>new StatusChoice(code,code==""?"Tất cả":RedeliveryPresentation.RequestStatus(code))).ToArray(),SelectedIndex=0};
    private sealed class StatusText(bool trip):IValueConverter
    {
        public object Convert(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)=>trip?Logistics.Admin.Wpf.ViewModels.TripPresentation.Status(value?.ToString()??""):RedeliveryPresentation.RequestStatus(value?.ToString()??"");
        public object ConvertBack(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)=>throw new NotSupportedException();
    }
    private readonly TextBlock message=new(){TextWrapping=TextWrapping.Wrap};
    private IReadOnlyList<RedeliveryRecord> rows=[];
    private CancellationTokenSource? lifetime;
    private int revision;
    public RedeliveryRecordsPanel(ITripApiClient api,Action<RedeliverySaved,RedeliveryRecord> open)
    {
        this.api=api;this.open=open;
        var body=new DockPanel{Margin=new Thickness(20)};Content=body;
        var tools=new StackPanel();DockPanel.SetDock(tools,Dock.Top);body.Children.Add(tools);
        tools.Children.Add(RedeliveryUi.Text("Hồ sơ giao bổ sung — gồm cả hồ sơ đã hoàn thành/hủy hoặc đã dùng hết nguồn",18,true));
        tools.Children.Add(RedeliveryUi.Text("Tìm mã hồ sơ, yêu cầu gốc/cha, khách hàng hoặc chuyến"));tools.Children.Add(search);tools.Children.Add(status);
        var actions=new WrapPanel();tools.Children.Add(actions);
        actions.Children.Add(RedeliveryUi.Button("Làm mới hồ sơ",async()=>await Reload()));
        actions.Children.Add(RedeliveryUi.Button("Mở hồ sơ giao bổ sung",async()=>await Open()));
        actions.Children.Add(RedeliveryUi.Button("Mở yêu cầu gốc",()=>{if(grid.SelectedItem is RedeliveryRecord{RootRequestId:{} id})new Requests.TransportRequestDetailWindow(id){Owner=Window.GetWindow(this)}.Show();}));
        actions.Children.Add(RedeliveryUi.Button("Mở chuyến nguồn",()=>{if(grid.SelectedItem is RedeliveryRecord{SourceTripId:{} id})new TripDetailWindow(api,id,true){Owner=Window.GetWindow(this)}.Show();}));
        actions.Children.Add(RedeliveryUi.Button("Mở chuyến bổ sung",()=>{if(grid.SelectedItem is RedeliveryRecord{TripId:{} id})new TripDetailWindow(api,id,true){Owner=Window.GetWindow(this)}.Show();}));
        tools.Children.Add(message);
        foreach(var (title,path) in new[]{("Hồ sơ",nameof(RedeliveryRecord.RequestCode)),("Giao bổ sung cho yêu cầu gốc",nameof(RedeliveryRecord.RootRequestCode)),("Khách hàng",nameof(RedeliveryRecord.Customer)),("Cha trực tiếp",nameof(RedeliveryRecord.ParentRequestCode)),("Chuyến nguồn",nameof(RedeliveryRecord.SourceTripCode)),("Trạng thái hồ sơ",nameof(RedeliveryRecord.Status)),("Chuyến bổ sung",nameof(RedeliveryRecord.TripCode)),("Trạng thái chuyến",nameof(RedeliveryRecord.TripStatus))})
            grid.Columns.Add(new DataGridTextColumn{Header=title,Binding=new Binding(path){Converter=path==nameof(RedeliveryRecord.Status)?new StatusText(false):path==nameof(RedeliveryRecord.TripStatus)?new StatusText(true):null},Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
        body.Children.Add(grid);grid.MouseDoubleClick+=async(_,_)=>await Open();
        search.TextChanged+=(_,_)=>Filter();status.SelectionChanged+=(_,_)=>Filter();
        Loaded+=async(_,_)=>{if(lifetime!=null)return;lifetime=new();await Reload();};
        Unloaded+=(_,_)=>{revision++;var old=lifetime;lifetime=null;old?.Cancel();old?.Dispose();};
    }
    private void Filter()
    {
        var keyword=search.Text.Trim();
        grid.ItemsSource=rows.Where(r=>$"{r.RequestCode} {r.RootRequestCode} {r.ParentRequestCode} {r.Customer} {r.SourceTripCode} {r.TripCode}".Contains(keyword,StringComparison.OrdinalIgnoreCase)
            &&(status.SelectedIndex==0||r.Status==status.SelectedValue?.ToString())).ToArray();
        message.Text=$"{grid.Items.Count} / {rows.Count} hồ sơ. Không phụ thuộc danh sách nguồn còn khả dụng.";
    }
    private async Task Reload()
    {
        if(lifetime==null)return;var token=lifetime.Token;var current=++revision;
        try{var loaded=await api.RedeliveryRecordsAsync(token);if(token.IsCancellationRequested||current!=revision)return;rows=loaded;Filter();}
        catch(Exception e){if(current==revision)message.Text=TripErrorMessage.From(e);}
    }
    internal Task ReloadAsync()=>Reload();
    private async Task Open()
    {
        if(lifetime==null||grid.SelectedItem is not RedeliveryRecord selected)return;var token=lifetime.Token;var current=revision;
        try{var saved=await api.GetRequestForRedeliveryAsync(selected.RequestId,token);if(!token.IsCancellationRequested&&current==revision)open(saved,selected);}
        catch(Exception e){if(current==revision)message.Text=TripErrorMessage.From(e);}
    }
}
