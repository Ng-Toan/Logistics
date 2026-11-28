using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

internal sealed class TripExecutionPanel : UserControl, IDisposable
{
    private readonly ITripApiClient api;
    private readonly long tripId;
    private readonly bool isAdmin;
    private readonly Func<bool> confirmWarehouse;
    private readonly StackPanel body = new() { Margin = new Thickness(20) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,8) };
    private readonly DispatcherTimer age = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly TextBlock gps = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource lifetime = new();
    private bool busy, uncertain;
    private DateTimeOffset? lastGps;
    private bool workEnded;
    private bool gpsReading;
    public void Dispose() { age.Stop(); lifetime.Cancel(); lifetime.Dispose(); }
    public TripExecutionPanel(ITripApiClient api, long tripId, bool isAdmin, Func<bool>? confirmWarehouse = null)
    {
        this.api = api; this.tripId = tripId; this.isAdmin = isAdmin;
        this.confirmWarehouse = confirmWarehouse ?? (() => MessageBox.Show(Window.GetWindow(this), "Xác nhận kho đã thực nhận các lượng vừa nhập?", "Xác nhận kho", MessageBoxButton.YesNo) == MessageBoxResult.Yes);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var reload = new Button { Content = "Tải lại kết quả thực hiện", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12,7,12,7) };
        reload.Click += async (_,_) => await ReloadAsync(); body.Children.Add(reload); body.Children.Add(message); body.Children.Add(gps);
        age.Tick += async (_,_) =>
        {
            GpsLabel();
            if (!isAdmin || workEnded || gpsReading || lifetime.IsCancellationRequested) return;
            gpsReading = true;
            try
            {
                var snapshot = await api.ExecutionGpsAsync(tripId,lifetime.Token);
                if (snapshot.LastLocation is { } location && (lastGps is null || location.RecordedAt >= lastGps)) lastGps = location.RecordedAt;
                if (snapshot.WorkCompletedAt is not null) workEnded = true;
                GpsLabel();
            }
            catch (OperationCanceledException) { }
            catch { gps.Text = "Chưa tải được vị trí mới; lần cập nhật cuối " + Time(lastGps); }
            finally { gpsReading = false; }
        };
        Loaded += async (_,_) => { age.Start(); await ReloadAsync(); };
        Unloaded += (_,_) => age.Stop();
    }
    private static string Time(DateTimeOffset? t) => t?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss") ?? "—";
    private void Text(string value, bool heading = false) => body.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap,
        FontSize = heading ? 17 : 13, FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0,8,0,5) });
    private void GpsLabel() => gps.Text = workEnded ? "Đã kết thúc công việc — đã dừng chia sẻ GPS."
        : lastGps is null ? "Chưa có vị trí GPS." : DateTimeOffset.UtcNow - lastGps > TimeSpan.FromSeconds(90)
            ? "Vị trí đã cũ · lần cập nhật cuối " + Time(lastGps) : "GPS cập nhật " + Time(lastGps);
    private async Task ReloadAsync()
    {
        if (busy) return; busy = true; message.Text = "Đang tải kết quả…";
        try { var p = await api.ExecutionAsync(tripId, lifetime.Token); uncertain = false; Render(p); message.Text = "Đã tải kết quả từ backend."; }
        catch (Exception ex) { message.Text = TripErrorMessage.From(ex); }
        finally { busy = false; }
    }
    private void Evidence(IReadOnlyList<ExecutionFile> files)
    {
        foreach (var file in files)
        {
            var button = new Button { Content = "Xem ảnh · " + file.Name, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,4) };
            button.Click += async (_,_) =>
            {
                button.IsEnabled = false;
                try
                {
                    var bytes = await api.ExecutionEvidenceAsync(tripId, file.Id, lifetime.Token);
                    using var stream = new MemoryStream(bytes);
                    var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
                    new Window { Owner = Window.GetWindow(this), Title = file.Name, Width = 850, Height = 700,
                        Content = new ScrollViewer { Content = new Image { Source = bitmap, Stretch = System.Windows.Media.Stretch.Uniform } } }.Show();
                }
                catch (Exception ex) { message.Text = TripErrorMessage.From(ex); }
                finally { button.IsEnabled = true; }
            };
            body.Children.Add(button);
        }
    }
    private void Render(ExecutionProgress p)
    {
        while (body.Children.Count > 3) body.Children.RemoveAt(3);
        lastGps = p.LastGpsAt; workEnded = p.WorkCompletedAt != null; GpsLabel();
        Text($"Khởi hành: {Time(p.DepartedAt)} · Xong điểm khách: {Time(p.CustomerCompletedAt)} · Kết thúc công việc: {Time(p.WorkCompletedAt)}");
        if (p.DepotReturn is { } r)
        {
            Text("Về Kho · " + r.Address, true);
            Text($"Bắt đầu về: {Time(r.StartedAt)} · Dự kiến tới: {Time(r.EstimatedAt)} · Đã về thực tế: {Time(r.ReturnedAt)}");
            if (r.UnavailableReason is { } reason) Text(reason);
        }
        if(p.NextConnection is { } n)
        {
            Text($"Chuyến tiếp theo {n.TripCode} · {n.Mode switch { "Direct"=>"Nối thẳng", "ViaDepot"=>"Qua Kho", _=>"Từ Kho" }} · Bốc: {Time(n.StartAt)}",true);
            if(n.Issue is not null)Text(n.Issue);
        }
        foreach (var s in p.Stops)
        {
            Text($"{(s.Kind == "Pickup" ? "Lấy" : "Giao")} · {s.Address}", true);
            Text($"{s.ContactName} · {s.ContactPhone} · Đến: {Time(s.ArrivedAt)} · Bốc/dỡ: {Time(s.ServiceStartedAt)} · Xong: {Time(s.CompletedAt)}");
            if (s.SkippedNoCargo) Text("Không có hàng để giao do không lấy được hàng; không ghi nhận ghé điểm.");
            foreach (var c in s.Cargo) Text($"{c.Name} ({c.Code}): kế hoạch {c.ExpectedQuantity} {c.Unit}/{c.ExpectedWeightKg} kg; thực tế {c.ActualQuantity?.ToString() ?? "—"}/{c.ActualWeightKg?.ToString() ?? "—"} kg. Chưa lấy {c.ExpectedQuantity-c.CollectedQuantity}; đã lấy chưa giao {c.CollectedQuantity-c.DeliveredQuantity}. {c.Reason}");
            Evidence(s.Evidence);
        }
        if (p.Handover is not { } h) return;
        Text("Bàn giao công ty · " + h.Address, true);
        if (h.IsLegacy) Text("Hồ sơ lịch sử thiếu căn cứ địa điểm; cần đối soát riêng, không tự nhận thành bàn giao công ty mới.");
        Text($"Đến: {Time(h.ArrivedAt)} · Bàn giao: {Time(h.HandedOverAt)} · Kho xác nhận: {Time(h.ConfirmedAt)}");
        Evidence(h.Evidence);
        var quantities = new List<(CargoActual Item, TextBox Input)>();
        foreach (var row in h.Items)
        {
            var lot = p.Stops.SelectMany(s => s.Cargo).FirstOrDefault(c => c.Id == row.CargoLotId);
            var condition = row.Condition switch { "Intact" => "Nguyên vẹn", "Damaged" => "Hư hỏng", "MissingParts" => "Thiếu bộ phận", _ => row.Condition };
            Text($"{lot?.Name ?? row.CargoLotId.ToString()} · tài xế bàn giao {row.Quantity} {lot?.Unit}. Tình trạng: {condition}. {row.Reason}");
            if (isAdmin && h.Status == "HandedOver" && !h.IsLegacy)
            {
                Text("Số lượng kho thực nhận:"); var q = new TextBox { MaxWidth = 250, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180 };
                body.Children.Add(q); quantities.Add((row,q));
            }
        }
        if (!isAdmin || h.Status != "HandedOver" || h.IsLegacy) return;
        var confirm = new Button { Content = "Xác nhận lượng kho thực nhận", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,12,0,12) };
        confirm.Click += async (_,_) =>
        {
            if (busy || uncertain) return;
            var items = new List<CargoActual>();
            foreach (var (row,q) in quantities)
            {
                if (!decimal.TryParse(q.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount != row.Quantity)
                { message.Text = "Cần kiểm đếm đúng lượng bàn giao. Chênh lệch được đối soát ngoài hệ thống trước khi xác nhận."; return; }
                items.Add(row with { Quantity = amount });
            }
            if (!confirmWarehouse()) return;
            busy = true; confirm.IsEnabled = false;
            try { Render(await api.ConfirmHandoverAsync(tripId, new(p.RowVersion, Guid.NewGuid(), items), lifetime.Token)); message.Text = "Đã xác nhận kho. Lượng này mới được dùng làm nguồn bổ sung."; }
            catch (Exception ex) { uncertain = true; message.Text = TripErrorMessage.From(ex) + " Tải lại trạng thái trước khi thao tác tiếp."; }
            finally { busy = false; if (!uncertain) confirm.IsEnabled = true; }
        };
        body.Children.Add(confirm);
    }
}
