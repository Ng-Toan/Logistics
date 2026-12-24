using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Requests;

public sealed class FulfillmentPanel:UserControl
{
    private readonly StackPanel body=new(){Margin=new(12)};
    private readonly HashSet<long> openingRequests = [];
    private readonly Dictionary<long,List<Button>> requestLinks = [];
    public static readonly DependencyProperty ProgressProperty=DependencyProperty.Register(nameof(Progress),typeof(RequestFulfillment),typeof(FulfillmentPanel),new PropertyMetadata(null,Changed));
    public static readonly DependencyProperty ShowProgressProperty=DependencyProperty.Register(nameof(ShowProgress),typeof(bool),typeof(FulfillmentPanel),new PropertyMetadata(true,Changed));
    public bool ShowProgress{get=>(bool)GetValue(ShowProgressProperty);set=>SetValue(ShowProgressProperty,value);}
    public static readonly DependencyProperty AllowTripNavigationProperty=DependencyProperty.Register(nameof(AllowTripNavigation),typeof(bool),typeof(FulfillmentPanel),new PropertyMetadata(false,Changed));
    public RequestFulfillment? Progress{get=>(RequestFulfillment?)GetValue(ProgressProperty);set=>SetValue(ProgressProperty,value);}
    public bool AllowTripNavigation{get=>(bool)GetValue(AllowTripNavigationProperty);set=>SetValue(AllowTripNavigationProperty,value);}
    public static readonly DependencyProperty CurrentRequestIdProperty=DependencyProperty.Register(nameof(CurrentRequestId),typeof(long),typeof(FulfillmentPanel),new PropertyMetadata(0L,Changed));
    public long CurrentRequestId{get=>(long)GetValue(CurrentRequestIdProperty);set=>SetValue(CurrentRequestIdProperty,value);}
    public static readonly DependencyProperty CurrentTripIdProperty=DependencyProperty.Register(nameof(CurrentTripId),typeof(long),typeof(FulfillmentPanel),new PropertyMetadata(0L,Changed));
    public long CurrentTripId{get=>(long)GetValue(CurrentTripIdProperty);set=>SetValue(CurrentTripIdProperty,value);}
    internal Action<long>? RequestNavigation {get;set;}
    internal Func<long,Task>? RequestNavigationAsync {get;set;}
    internal Action<long>? TripNavigation {get;set;}
    public FulfillmentPanel()
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/Logistics.Admin.Wpf;component/Resources/FluentWorkspace.xaml",UriKind.Relative)});
        Content=body;Build();
    }
    private static void Changed(DependencyObject target,DependencyPropertyChangedEventArgs args)=>((FulfillmentPanel)target).Build();
    private void Text(string text,bool heading=false)=>body.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,4,0,8),FontWeight=heading?FontWeights.SemiBold:FontWeights.Normal,FontSize=heading?16:13,Foreground=new SolidColorBrush(Color.FromRgb(51,65,85))});
    private Button Link(string text,Func<Task> open)
    {
        var b=new Button{Content=text,Tag="Open24",Style=(Style)FindResource("WorkspaceToolbarButton"),Height=38,
            HorizontalAlignment=HorizontalAlignment.Left,Margin=new(0,0,8,6),Padding=new(12,0,12,0)};
        b.Click+=async(_,_)=>
        {
            if(!b.IsEnabled)return;
            b.IsEnabled=false;
            try{await open();}
            catch(Exception error) when(error is not OutOfMemoryException){Text("Không mở được chi tiết. Vui lòng thử lại.");}
            finally{b.IsEnabled=true;}
        };
        return b;
    }
    private Button RequestLink(string text,long id)
    {
        var button=Link(text,()=>Request(id));
        button.ToolTip="Xem chi tiết yêu cầu vận chuyển";
        if(!requestLinks.TryGetValue(id,out var links))requestLinks[id]=links=[];
        links.Add(button);button.IsEnabled=!openingRequests.Contains(id);
        return button;
    }
    private async Task Request(long id)
    {
        if(id==CurrentRequestId || !openingRequests.Add(id))return;
        SetRequestLinksEnabled(id,false);
        try
        {
            if(RequestNavigationAsync is {} asyncOpen)await asyncOpen(id);
            else if(RequestNavigation is {} open)open(id);
            else await TransportRequestDetailWindow.OpenOrActivate(id,Window.GetWindow(this)).InitialLoad;
        }
        finally{openingRequests.Remove(id);SetRequestLinksEnabled(id,true);}
    }
    private void SetRequestLinksEnabled(long id,bool enabled)
    {if(requestLinks.TryGetValue(id,out var links))foreach(var link in links)link.IsEnabled=enabled;}
    private void Trip(long id)
    {
        if(id==CurrentTripId)return;
        if(TripNavigation is {} open)open(id);
        else if(Window.GetWindow(this) is TransportRequestDetailWindow request&&request.TryReturnToTrip(id))return;
        else Trips.TripDetailWindow.OpenOrActivate(App.Services.GetRequiredService<ITripApiClient>(),id,true,Window.GetWindow(this));
    }
    private void Build()
    {
        body.Children.Clear();requestLinks.Clear();var p=Progress;if(ShowProgress)Text(FulfillmentPresentation.Label(p),true);if(p==null){if(!ShowProgress)Text("Chưa có căn cứ nghĩa vụ vận chuyển.");return;}
        if(p.RootRequestId is {} root)
        {
            Text(p.RequestId==root?$"Yêu cầu gốc {p.RootRequestCode}":$"Hồ sơ giao bổ sung · Thuộc yêu cầu gốc {p.RootRequestCode}",true);
            if(root==CurrentRequestId)Text($"Đang xem yêu cầu gốc {p.RootRequestCode}");
            else body.Children.Add(RequestLink($"Mở yêu cầu gốc {p.RootRequestCode}",root));
        }
        if(ShowProgress)Text($"Trạng thái hồ sơ đang xem: {FulfillmentPresentation.Status(p.RequestStatus)} · Trạng thái yêu cầu gốc: {FulfillmentPresentation.Status(p.RootStatus)}");
        foreach(var issue in p.Issues)Text(FulfillmentPresentation.Issue(issue));
        if(p.NeedsStatusReconciliation)Text(FulfillmentPresentation.HistoryWarning(p));
        Text("Nghĩa vụ gốc và thực giao lũy kế",true);Text("Các lần giao bổ sung thực hiện cùng nghĩa vụ gốc; không cộng thêm vào lượng ban đầu.");
        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            MinHeight = 75,
            MaxHeight = 320,
            Margin = new Thickness(0, 0, 0, 12),
            ItemsSource = p.RootLines.Select(l => new Line(l)).ToArray()
        };
        NestedScrollBehavior.SetForwardWheel(grid, true);
        if(TryFindResource("WorkspaceDataGrid") is Style gridStyle)grid.Style=gridStyle;
        var cell=new Style(typeof(TextBlock));cell.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.Wrap));
        foreach(var (title,path,width) in new[]{("Lô hàng","Cargo",190d),("Nghĩa vụ gốc","Obligation",160d),("Đã giao lũy kế","Delivered",160d),("Còn lại","Remaining",160d),("Phần chưa giao","Breakdown",310d)})
            grid.Columns.Add(new DataGridTextColumn{Header=title,Binding=new Binding(path),Width=CurrentTripId>0&&path=="Breakdown"?new DataGridLength(1,DataGridLengthUnitType.Star):new DataGridLength(width),MinWidth=path=="Breakdown"?240:100,ElementStyle=cell});
        body.Children.Add(grid);
        if(p.RequestId!=p.RootRequestId&&p.RequestStatus=="CANCELLED")Text("Hồ sơ giao bổ sung đã hủy; nghĩa vụ của yêu cầu gốc vẫn được giữ.");
        else if(p.RequestId!=p.RootRequestId)
        {
            Text($"Phạm vi hồ sơ bổ sung: {(p.ScopeObligationsComplete?"Đã đủ nghĩa vụ của nhánh":"Chưa đủ nghĩa vụ của nhánh")} · {(p.ScopeTripsCompleted?"Đã hoàn tất vận hành":"Chưa hoàn tất vận hành")}");
            foreach(var l in p.ScopeLines)Text($"{l.CargoCode}: kế hoạch {Amount(l.Quantity,l.WeightKg,l.Unit)}, đã giao lũy kế nhánh {Amount(l.DeliveredQuantity,l.DeliveredWeightKg,l.Unit)}.");
        }
        Text("Các lần thực hiện",true);
        foreach(var e in p.Executions)
        {
            var title=$"{(e.IsSupplement?"Hồ sơ giao bổ sung":"Yêu cầu gốc")} {e.RequestCode} · {FulfillmentPresentation.Status(e.RequestStatus)}";
            Text(title);
            if(e.TripId.HasValue)Text($"{e.TripCode} · {FulfillmentPresentation.TripStatus(e.TripStatus)} · {TripOutcome.Label(e.DeliveryOutcome)}");
            var links=new WrapPanel();
            if(e.RequestId==CurrentRequestId)links.Children.Add(new TextBlock{Text="Đang xem",Foreground=new SolidColorBrush(Color.FromRgb(29,78,216)),FontWeight=FontWeights.SemiBold,Margin=new(0,6,12,8)});
            else if(CurrentTripId==0||e.RequestId!=p.RootRequestId)links.Children.Add(RequestLink("Mở hồ sơ",e.RequestId));
            if(AllowTripNavigation&&e.TripId is {} trip&&trip!=CurrentTripId)
            {
                var back=Window.GetWindow(this) is TransportRequestDetailWindow request&&request.CanReturnToTrip(trip);
                var link=Link($"{(back?"Quay lại chuyến":"Mở chuyến")} {e.TripCode}",()=>{Trip(trip);return Task.CompletedTask;});
                link.ToolTip=back?"Đóng chi tiết yêu cầu và quay lại cửa sổ chuyến đang mở":"Xem chi tiết chuyến vận chuyển";links.Children.Add(link);
            }
            else if(e.TripId==CurrentTripId&&CurrentTripId>0)links.Children.Add(new TextBlock{Text="Đang xem chuyến này",Foreground=new SolidColorBrush(Color.FromRgb(100,116,139)),Margin=new(0,8,8,6)});
            body.Children.Add(links);
        }
        Text("Hoàn tất vận chuyển chưa đồng nghĩa đã thanh toán đủ hoặc đã đóng hồ sơ.");
    }
    private static string Amount(decimal q,decimal kg,string unit)=>$"{FulfillmentPresentation.Number(q)} {unit} / {FulfillmentPresentation.Number(kg)} kg";
    private sealed record Line(FulfillmentLine Value)
    {
        public string Cargo=>$"{Value.CargoCode} · {Value.CargoName}";
        public string Obligation=>Amount(Value.Quantity,Value.WeightKg,Value.Unit);
        public string Delivered=>Amount(Value.DeliveredQuantity,Value.DeliveredWeightKg,Value.Unit);
        public string Remaining=>Amount(Value.RemainingQuantity,Value.RemainingWeightKg,Value.Unit);
        public string Breakdown=>$"Chưa lấy: {Amount(Value.UncollectedQuantity,Value.UncollectedWeightKg,Value.Unit)}; trên xe: {Amount(Value.OnVehicleQuantity,Value.OnVehicleWeightKg,Value.Unit)}; Kho: {Amount(Value.AtWarehouseQuantity,Value.AtWarehouseWeightKg,Value.Unit)}; tổ chức giao bổ sung: {Amount(Value.OrganizedQuantity,Value.OrganizedWeightKg,Value.Unit)}";
    }
}
