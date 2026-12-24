using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

internal sealed class RedeliveryRecordsPanel:UserControl
{
    private readonly ITripApiClient api;
    private readonly Action<RedeliverySaved,RedeliveryRecord> open;
    private readonly DataGrid grid=new(){Name="RedeliveryRecordsGrid",AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,SelectionMode=DataGridSelectionMode.Single};
    private readonly FluentSearchBox search = new()
    {
        Name = "RedeliveryRecordsSearch", MinWidth = 240, MinHeight = 36, ClearButtonEnabled = true,
        PlaceholderText = "Tìm hồ sơ, yêu cầu, khách hàng hoặc chuyến"
    };
    private sealed record StatusChoice(string Code,string Label);
    private readonly ComboBox status=new(){MinWidth=170,DisplayMemberPath="Label",SelectedValuePath="Code",ItemsSource=new[]{"","Draft","ReadyForDispatch","Dispatched","InProgress","Completed","Closed","Cancelled"}.Select(code=>new StatusChoice(code,code==""?"Tất cả trạng thái":RedeliveryPresentation.RequestStatus(code))).ToArray(),SelectedIndex=0};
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
        RedeliveryUi.Resources(Resources);
        grid.SetResourceReference(StyleProperty, "WorkspaceDataGrid");
        status.SetResourceReference(StyleProperty, "WorkspaceChoiceFilter");
        search.SetResourceReference(StyleProperty, typeof(global::Wpf.Ui.Controls.TextBox));
        var body=new DockPanel{Margin=new Thickness(0,12,0,0)};Content=body;
        var tools=new StackPanel();DockPanel.SetDock(tools,Dock.Top);body.Children.Add(tools);
        var filters = new Grid();
        filters.ColumnDefinitions.Add(new ColumnDefinition());
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        search.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(status, 1);
        filters.Children.Add(search);
        filters.Children.Add(status);
        tools.Children.Add(RedeliveryUi.Card(filters));
        var actions=new WrapPanel();tools.Children.Add(actions);
        actions.Children.Add(RedeliveryUi.Button("Làm mới hồ sơ",async()=>await Reload()));
        actions.Children.Add(RedeliveryUi.Button("Mở hồ sơ giao bổ sung",async()=>await Open()));
        actions.Children.Add(RedeliveryUi.Button("Mở yêu cầu gốc",()=>{if(grid.SelectedItem is RedeliveryRecord{RootRequestId:{} id})new Requests.TransportRequestDetailWindow(id){Owner=Window.GetWindow(this)}.Show();}));
        actions.Children.Add(RedeliveryUi.Button("Mở chuyến nguồn",()=>{if(grid.SelectedItem is RedeliveryRecord{SourceTripId:{} id})new TripDetailWindow(api,id,true){Owner=Window.GetWindow(this)}.Show();}));
        actions.Children.Add(RedeliveryUi.Button("Mở chuyến bổ sung",()=>{if(grid.SelectedItem is RedeliveryRecord{TripId:{} id})new TripDetailWindow(api,id,true){Owner=Window.GetWindow(this)}.Show();}));
        tools.Children.Add(message);
        var statusStyle = (Style)FindResource("WorkspaceStatusPill");
        foreach (var (title, path) in new[] { ("Hồ sơ", nameof(RedeliveryRecord.RequestCode)), ("Giao bổ sung cho yêu cầu gốc", nameof(RedeliveryRecord.RootRequestCode)), ("Khách hàng", nameof(RedeliveryRecord.Customer)), ("Cha trực tiếp", nameof(RedeliveryRecord.ParentRequestCode)), ("Chuyến nguồn", nameof(RedeliveryRecord.SourceTripCode)), ("Trạng thái hồ sơ", nameof(RedeliveryRecord.Status)), ("Chuyến bổ sung", nameof(RedeliveryRecord.TripCode)), ("Trạng thái chuyến", nameof(RedeliveryRecord.TripStatus)) })
        {
            var hasStatus = path is nameof(RedeliveryRecord.Status) or nameof(RedeliveryRecord.TripStatus);
            var column = new DataGridTextColumn
            {
                Header = title,
                Binding = new Binding(path) { Converter = hasStatus ? new StatusText(path == nameof(RedeliveryRecord.TripStatus)) : null },
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            };
            if (hasStatus) column.ElementStyle = statusStyle;
            grid.Columns.Add(column);
        }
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
