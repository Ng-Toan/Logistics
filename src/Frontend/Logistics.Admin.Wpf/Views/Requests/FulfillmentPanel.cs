using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Requests;

public sealed class FulfillmentPanel:UserControl
{
    private readonly StackPanel body=new(){Margin=new(12)};
    public static readonly DependencyProperty ProgressProperty=DependencyProperty.Register(nameof(Progress),typeof(RequestFulfillment),typeof(FulfillmentPanel),new PropertyMetadata(null,Changed));
    public static readonly DependencyProperty ShowProgressProperty=DependencyProperty.Register(nameof(ShowProgress),typeof(bool),typeof(FulfillmentPanel),new PropertyMetadata(true,Changed));
    public bool ShowProgress{get=>(bool)GetValue(ShowProgressProperty);set=>SetValue(ShowProgressProperty,value);}
    public static readonly DependencyProperty AllowTripNavigationProperty=DependencyProperty.Register(nameof(AllowTripNavigation),typeof(bool),typeof(FulfillmentPanel),new PropertyMetadata(false,Changed));
    public RequestFulfillment? Progress{get=>(RequestFulfillment?)GetValue(ProgressProperty);set=>SetValue(ProgressProperty,value);}
    public bool AllowTripNavigation{get=>(bool)GetValue(AllowTripNavigationProperty);set=>SetValue(AllowTripNavigationProperty,value);}
    internal Action<long>? RequestNavigation {get;set;}
    internal Action<long>? TripNavigation {get;set;}
    public FulfillmentPanel(){Content=body;Build();}
    private static void Changed(DependencyObject target,DependencyPropertyChangedEventArgs args)=>((FulfillmentPanel)target).Build();
    private void Text(string text,bool heading=false)=>body.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,4,0,8),FontWeight=heading?FontWeights.SemiBold:FontWeights.Normal,FontSize=heading?16:13,Foreground=new SolidColorBrush(Color.FromRgb(51,65,85))});
    private static Button Link(string text,Action open)
    {var b=new Button{Content=text,Margin=new(0,0,8,6),Padding=new(10,5,10,5)};b.Click+=(_,_)=>open();return b;}
    private void Request(long id){if(RequestNavigation is {} open)open(id);else new TransportRequestDetailWindow(id){Owner=Window.GetWindow(this)}.Show();}
    private void Trip(long id){if(TripNavigation is {} open)open(id);else new Trips.TripDetailWindow(App.Services.GetRequiredService<ITripApiClient>(),id,true){Owner=Window.GetWindow(this)}.Show();}
    private void Build()
    {
        body.Children.Clear();var p=Progress;if(ShowProgress)Text(FulfillmentPresentation.Label(p),true);if(p==null){if(!ShowProgress)Text("Chưa có căn cứ nghĩa vụ vận chuyển.");return;}
        if(p.RootRequestId is {} root)
        {
            Text(p.RequestId==root?$"Yêu cầu gốc {p.RootRequestCode}":$"Hồ sơ giao bổ sung · Thuộc yêu cầu gốc {p.RootRequestCode}",true);
            body.Children.Add(Link($"Mở yêu cầu gốc {p.RootRequestCode}",()=>Request(root)));
        }
        if(ShowProgress)Text($"Trạng thái hồ sơ đang xem: {FulfillmentPresentation.Status(p.RequestStatus)} · Trạng thái yêu cầu gốc: {FulfillmentPresentation.Status(p.RootStatus)}");
        foreach(var issue in p.Issues)Text(FulfillmentPresentation.Issue(issue));
        if(p.NeedsStatusReconciliation)Text("Trạng thái lưu chưa khớp chứng cứ hiện có; cần Admin đối chiếu tiến độ. Không tự xác nhận đã hoàn thành.");
        Text("Nghĩa vụ gốc và thực giao lũy kế",true);Text("Các lần giao bổ sung thực hiện cùng nghĩa vụ gốc; không cộng thêm vào lượng ban đầu.");
        var grid=new DataGrid{AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,MinHeight=75,MaxHeight=270,Margin=new(0,0,0,12),ItemsSource=p.RootLines.Select(l=>new Line(l)).ToArray()};
        if(TryFindResource("WorkspaceDataGrid") is Style gridStyle)grid.Style=gridStyle;
        var cell=new Style(typeof(TextBlock));cell.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.Wrap));
        foreach(var (title,path,width) in new[]{("Lô hàng","Cargo",190d),("Nghĩa vụ gốc","Obligation",160d),("Đã giao lũy kế","Delivered",160d),("Còn lại","Remaining",160d),("Phần chưa giao","Breakdown",310d)})
            grid.Columns.Add(new DataGridTextColumn{Header=title,Binding=new Binding(path),Width=width,ElementStyle=cell});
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
            var links=new WrapPanel();links.Children.Add(Link("Mở hồ sơ",()=>Request(e.RequestId)));
            if(AllowTripNavigation&&e.TripId is {} trip)links.Children.Add(Link($"Mở chuyến {e.TripCode}",()=>Trip(trip)));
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
