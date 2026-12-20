using System.Windows;
using Logistics.Contracts.Trips;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripDetailWindow : Window
{
    private TripAssignmentViewModel? operations;
    internal long TripId { get; }
    private static readonly ConditionalWeakTable<Dispatcher, Dictionary<long, TripDetailWindow>> OpenWindows = new();
    private static Dictionary<long, TripDetailWindow> CurrentWindows => OpenWindows.GetValue(Dispatcher.CurrentDispatcher, _ => []);

    public static TripDetailWindow OpenOrActivate(ITripApiClient api, long tripId, bool isAdmin, Window? owner = null)
        => OpenOrActivate(tripId, owner, id => new TripDetailWindow(api, id, isAdmin));

    internal static TripDetailWindow OpenOrActivate(long tripId, Window? owner, Func<long, TripDetailWindow> create)
    {
        owner?.Dispatcher.VerifyAccess();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tripId);
        if (CurrentWindows.TryGetValue(tripId, out var existing))
        {
            ActivateExisting(existing);
            return existing;
        }
        var window = create(tripId);
        // Register before Show/Loaded so repeated clicks also reuse a pending read.
        CurrentWindows.Add(tripId, window);
        window.Closed += (_, _) => ForgetWindow(tripId, window);
        try
        {
            var maximize=false;
            if (owner is { IsLoaded: true })
            {
                window.Owner = owner;
                maximize=owner.WindowState==WindowState.Maximized;
            }
            window.Show();
            if(maximize)window.WindowState=WindowState.Maximized;
            return window;
        }
        catch
        {
            ForgetWindow(tripId, window);
            window.Close();
            throw;
        }
    }

    private static void ForgetWindow(long id, TripDetailWindow window)
    {
        if (CurrentWindows.GetValueOrDefault(id) == window) CurrentWindows.Remove(id);
    }
    private static void ActivateExisting(TripDetailWindow window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        var target = window.OwnedWindows.Cast<Window>().LastOrDefault(w => w.IsVisible && w.IsEnabled) ?? window;
        target.Activate();
    }
    private bool RegisterWindow(long id)
    {
        if (CurrentWindows.TryGetValue(id, out var existing) && existing != this)
        {
            ActivateExisting(existing);
            Close();
            return false;
        }
        CurrentWindows[id] = this;
        return true;
    }
    internal TripDetailWindow(ITripApiClient api,long id,bool isAdmin)
    {
        TripId=id;
        InitializeComponent(); ConfigureLayout();
        OperationalPanel.UseEmbeddedLayout();
        AddFulfillmentTab(isAdmin,id);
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
        var cancelling = false;
        Closing += (_, args) => { if (cancelling) args.Cancel = true; };
        CancelFramework.Click += async (_, _) =>
        {
            if (!isAdmin || cancelling || operations.Detail is not { CancellationOption: { } option } detail) return;
            var reason = AskCancellationReason(detail.Trip, option);
            if (reason == null) return;
            cancelling = true;
            IsEnabled = false;
            try
            {
                await api.CancelFrameworkAsync(id, new(detail.Trip.RowVersion, option.RequestVersion, reason));
                MessageBox.Show(this, "Đã hủy chuyến và đơn. Nếu cần tiếp tục, hãy nhân bản đơn trong Yêu cầu vận chuyển.", "Đã hủy");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Cần kiểm tra lại trạng thái chuyến và đơn. {ex.Message}", "Hủy chuyến và đơn");
            }
            finally
            {
                CancelFramework.Visibility = Visibility.Collapsed;
                cancelling = false;
                IsEnabled = true;
                await operations.ReloadAsync();
            }
        };
        DetailFeedback.SetBinding(TextBlock.TextProperty,new Binding(nameof(TripAssignmentViewModel.Message)){Source=operations});
        operations.PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName is not ("" or nameof(TripAssignmentViewModel.Detail))) return;
            DataContext=operations.Detail is { } detail ? new DetailViewModel(detail) : null;
            CancelFramework.Visibility = isAdmin && operations.Detail?.CancellationOption != null
                ? Visibility.Visible : Visibility.Collapsed;
        };
        Loaded+=async(_,_)=>{if(RegisterWindow(id))await operations.SelectTripAsync(id);};
        Closed+=(_,_)=>{ForgetWindow(id,this);operations.Dispose();};
    }
    private string? AskCancellationReason(TripSummaryResponse trip, FrameworkCancellation option)
    {
        var dialog = new Window { Owner = this, Title = "Hủy chuyến và đơn", Width = 490,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{trip.TripCode} · {trip.RequestCode} · {trip.CustomerName}\n" +
                $"{option.AgreementNumber} · {option.Status} · {option.Amount:N0} đ\n\n" +
                "Không thể phân công lần đầu. Bạn có thể quay lại để chờ hợp đồng có hiệu lực. " +
                "Xác nhận sẽ hủy cả chuyến và đơn, giữ lịch sử và giá đã duyệt.\n\nLý do hủy (bắt buộc)" });
        var reason = new TextBox { MinHeight = 68, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        form.Children.Add(reason);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(new Button { Content = "Quay lại", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) });
        var confirm = new Button { Content = "Xác nhận hủy", IsEnabled = false, Padding = new Thickness(12, 6, 12, 6) };
        reason.TextChanged += (_, _) => confirm.IsEnabled = !string.IsNullOrWhiteSpace(reason.Text);
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(confirm);
        form.Children.Add(buttons);
        dialog.Content = form;
        return dialog.ShowDialog() == true ? reason.Text.Trim() : null;
    }

    internal TripDetailWindow(TripDetailResponse detail)
    {
        TripId=detail.Trip.Id;
        InitializeComponent();
        ConfigureLayout();
        AddFulfillmentTab(false,detail.Trip.Id);
        OperationsTab.Visibility=Visibility.Collapsed;
        DataContext = new DetailViewModel(detail);
    }
    private async void Reload_Click(object sender,RoutedEventArgs e) {if(operations is not null)await operations.ReloadAsync();}
    private void Close_Click(object sender,RoutedEventArgs e)=>Close();
    private void ConfigureLayout()
    {
        // Limit only the initial size. A permanent MaxHeight also clips maximized
        // windows and exposes the owner's toolbar underneath this window.
        Height=Math.Min(Height,Math.Max(MinHeight,SystemParameters.WorkArea.Height-24));
        Width=Math.Min(Width,Math.Max(MinWidth,SystemParameters.WorkArea.Width-24));
        void Reflow()=>OverviewFields.Columns=(ActualWidth>0?ActualWidth:Width)<960?2:3;
        SizeChanged+=(_,e)=>{if(e.WidthChanged)Reflow();};Reflow();
    }
    private void AddFulfillmentTab(bool admin,long tripId)
    {
        var panel=new Requests.FulfillmentPanel{AllowTripNavigation=admin,CurrentTripId=tripId};
        panel.SetBinding(Requests.FulfillmentPanel.ProgressProperty,new Binding(nameof(DetailViewModel.Fulfillment)));
        ((TabControl)OperationsTab.Parent).Items.Add(new TabItem{Header="Hồ sơ dịch vụ gốc",Content=new ScrollViewer{Content=new Border{Style=(Style)FindResource("TripDetailCard"),Margin=new Thickness(22,18,22,18),Child=panel},VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}});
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
