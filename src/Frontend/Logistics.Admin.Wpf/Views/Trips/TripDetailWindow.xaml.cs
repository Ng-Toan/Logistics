using System.Windows;
using Logistics.Contracts.Trips;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripDetailWindow : Window
{
    private TripAssignmentViewModel? operations;
    internal TripDetailWindow(ITripApiClient api,long id,bool isAdmin)
    {
        InitializeComponent(); MaxHeight=Math.Max(480,SystemParameters.WorkArea.Height-24);
        AddFulfillmentTab(isAdmin);
        var execution = new TripExecutionPanel(api, id, isAdmin);
        if(isAdmin)
        {
            var failure=new TripFailurePanel(api,id,incidentId=>
            {
                var view=new Incidents.IncidentView(App.Services.GetRequiredService<IIncidentApiClient>(),api,incidentId);
                new Window{Owner=this,Title="Chi tiết sự cố",Width=1200,Height=760,Content=view}.Show();
            },async()=>{if(operations!=null)await operations.ReloadAsync();});
            ((TabControl)OperationsTab.Parent).Items.Add(new TabItem{Header="Kết thúc do sự cố",Content=failure});
            Closed+=(_,_)=>failure.Dispose();
            var completion=new TripCompletionPanel(api,id);
            ((TabControl)OperationsTab.Parent).Items.Add(new TabItem{Header="Kiểm tra kết quả / hoàn tất",Content=completion});
            Closed+=(_,_)=>completion.Dispose();
        }
        ((TabControl)OperationsTab.Parent).Items.Add(new TabItem { Header = "Thực hiện / bằng chứng / kho", Content = execution });
        if (isAdmin) ((TabControl)OperationsTab.Parent).Items.Add(new TabItem {
            Header = "Đổi kế hoạch đã phân công", Content = new AssignedTripReplanPanel(api, id) });
        Closed += (_,_) => execution.Dispose();
        operations=new(api,isAdmin,false); OperationalPanel.DataContext=operations;
        DetailReload.Visibility=Visibility.Visible;
        DetailFeedback.SetBinding(TextBlock.TextProperty,new Binding(nameof(TripAssignmentViewModel.Message)){Source=operations});
        operations.PropertyChanged+=(_,e)=>
        { if(e.PropertyName is "" or nameof(TripAssignmentViewModel.Detail)) DataContext=operations.Detail is { } detail ? new DetailViewModel(detail) : null; };
        Loaded+=async(_,_)=>await operations.SelectTripAsync(id);
        Closed+=(_,_)=>operations.Dispose();
    }
    internal TripDetailWindow(TripDetailResponse detail)
    {
        InitializeComponent();
        AddFulfillmentTab(false);
        OperationsTab.Visibility=Visibility.Collapsed;
        DataContext = new DetailViewModel(detail);
    }
    private async void Reload_Click(object sender,RoutedEventArgs e) {if(operations is not null)await operations.ReloadAsync();}
    private void AddFulfillmentTab(bool admin)
    {
        var panel=new Requests.FulfillmentPanel{AllowTripNavigation=admin};
        panel.SetBinding(Requests.FulfillmentPanel.ProgressProperty,new Binding(nameof(DetailViewModel.Fulfillment)));
        ((TabControl)OperationsTab.Parent).Items.Add(new TabItem{Header="Hồ sơ dịch vụ gốc",Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
    }

    public sealed class DetailViewModel
    {
        public DetailViewModel(TripDetailResponse detail)
        {
            Fulfillment=detail.Fulfillment;
            TripCode = detail.Trip.TripCode;
            RequestCode = detail.Trip.RequestCode;
            CustomerName = detail.Trip.CustomerName;
            Status = detail.Trip.Status switch
            {
                "WaitingAssignment" => "Chờ phân công",
                "Assigned" => "Đã phân công",
                "InProgress" => "Đang thực hiện",
                "Completed" => "Đã hoàn thành",
                "Failed" => "Giao thất bại",
                "Paused" => "Tạm dừng",
                "AwaitingReconciliation" => "Chờ đối soát",
                _ => detail.Trip.Status
            };
            DeliveryOutcome=TripOutcome.Label(detail.Trip.DeliveryOutcome); DriverName=new TripListRow(detail.Trip).Driver;
            PlannedStart = Format(detail.Trip.PlannedStartAt);
            PlannedEnd = Format(detail.Trip.PlannedEndAt);
            ExecutionStart = detail.Trip.ExecutionStartAt is null ? "Chưa có kế hoạch tính toán" : TripPresentation.Time(detail.Trip.ExecutionStartAt);
            ExecutionCompletion = TripPresentation.Time(detail.Trip.ExecutionCompletionAt);
            Occupied = TripPresentation.Time(detail.Trip.OccupiedUntil);
            Stops = detail.Stops.Select(stop => new StopViewModel(
                $"{stop.SequenceNumber:00} · {(stop.StopType == "Pickup" ? "Điểm lấy hàng" : "Điểm giao hàng")}",
                stop.Address,
                $"Liên hệ: {stop.ContactName} · {stop.ContactPhone}",
                stop.WindowStartAt is null && stop.WindowEndAt is null ? "" : $"Khung giờ lịch sử (không áp dụng lập lịch): {Format(stop.WindowStartAt)} – {Format(stop.WindowEndAt)}",
                string.IsNullOrWhiteSpace(stop.Note) ? "" : $"Ghi chú: {stop.Note}"))
                .ToArray();
            CargoLots = detail.CargoLots.Select(cargo => new CargoViewModel(
                $"{cargo.CargoName} · {cargo.CargoCode}",
                $"{cargo.Quantity} {cargo.Unit} · {cargo.WeightKg} kg · " +
                $"Lấy tại điểm #{detail.Stops.FirstOrDefault(stop => stop.RequestStopId == cargo.PickupStopId)?.SequenceNumber} · " +
                $"Giao tại điểm #{detail.Stops.FirstOrDefault(stop => stop.RequestStopId == cargo.DeliveryStopId)?.SequenceNumber}"))
                .ToArray();
        }

        public string TripCode { get; }
        public Logistics.Contracts.TransportRequests.RequestFulfillment? Fulfillment { get; }
        public string RequestCode { get; }
        public string CustomerName { get; }
        public string Status { get; }
        public string DeliveryOutcome { get; }
        public string DriverName { get; }
        public string PlannedStart { get; }
        public string PlannedEnd { get; }
        public string ExecutionStart { get; }
        public string ExecutionCompletion { get; }
        public string Occupied { get; }
        public IReadOnlyList<StopViewModel> Stops { get; }
        public IReadOnlyList<CargoViewModel> CargoLots { get; }

        private static string Format(DateTimeOffset? value) => value is null ? "—" : Format(value.Value);
        private static string Format(DateTimeOffset value) => value.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm");
    }

    public sealed record StopViewModel(string Heading, string Address, string Contact, string Window, string Note);
    public sealed record CargoViewModel(string Heading, string Description);
}
