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
    internal Func<bool>? ConfirmAdminRecording { get; set; }
    internal Func<Task<(string Name,string Mime,byte[] Bytes)?>>? AdminEvidencePicker { get; set; }
    private readonly StackPanel body = new() { Margin = new Thickness(20) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,8) };
    private readonly DispatcherTimer age = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly TextBlock gps = new() { TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? lifetime;
    private int generation;
    private bool disposed,writePending;
    private bool busy, uncertain;
    private DateTimeOffset? lastGps;
    private bool workEnded;
    private bool gpsReading;
    private Panel? renderTarget;
    private bool Current(int epoch,CancellationToken token)=>!disposed&&lifetime!=null&&epoch==generation&&!token.IsCancellationRequested;
    private void Stop()
    {
        age.Stop();var stopped=lifetime;lifetime=null;generation++;busy=false;gpsReading=false;
        if(writePending)uncertain=true;
        if(stopped!=null)try{stopped.Cancel();}finally{stopped.Dispose();}
    }
    public void Dispose() { if(disposed)return;disposed=true;Stop(); }
    public TripExecutionPanel(ITripApiClient api, long tripId, bool isAdmin, Func<bool>? confirmWarehouse = null)
    {
        this.api = api; this.tripId = tripId; this.isAdmin = isAdmin;
        TripDetailUi.Install(this);body.Margin=new(22,18,22,18);
        this.confirmWarehouse = confirmWarehouse ?? (() => MessageBox.Show(Window.GetWindow(this), "Xác nhận kho đã thực nhận các lượng vừa nhập?", "Xác nhận kho", MessageBoxButton.YesNo) == MessageBoxResult.Yes);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
        var reload = new Button { Content = "Tải lại kết quả thực hiện", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12,7,12,7) };
        TripDetailUi.Button(reload,"ArrowClockwise24");reload.Margin=new(0,0,0,4);
        message.SetResourceReference(StyleProperty,"TripDetailHint");gps.SetResourceReference(StyleProperty,"TripDetailHint");
        reload.Click += async (_,_) => await ReloadAsync(); body.Children.Add(reload); body.Children.Add(message); body.Children.Add(gps);
        age.Tick += async (_,_) =>
        {
            if(lifetime==null||disposed)return;
            var epoch=generation;var token=lifetime.Token;
            GpsLabel();
            if (!isAdmin || workEnded || gpsReading) return;
            gpsReading = true;
            try
            {
                var snapshot = await api.ExecutionGpsAsync(tripId,token);
                if(!Current(epoch,token))return;
                if (snapshot.LastLocation is { } location && (lastGps is null || location.RecordedAt >= lastGps)) lastGps = location.RecordedAt;
                if (snapshot.WorkCompletedAt is not null) workEnded = true;
                GpsLabel();
            }
            catch (OperationCanceledException) { }
            catch { if(Current(epoch,token))gps.Text = "Chưa tải được vị trí mới; lần cập nhật cuối " + Time(lastGps); }
            finally { if(Current(epoch,token))gpsReading = false; }
        };
        Loaded += async (_,_) => { if(disposed||lifetime!=null)return;lifetime=new();generation++;age.Start();await ReloadAsync(); };
        Unloaded += (_,_) => Stop();
    }
    private static string Time(DateTimeOffset? t) => t?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss") ?? "—";
    private void Text(string value, bool heading = false) => (renderTarget??body).Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap,
        FontSize = heading ? 17 : 13, FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0,8,0,5) });
    private void GpsLabel() => gps.Text = workEnded ? "Đã kết thúc công việc — đã dừng chia sẻ GPS."
        : lastGps is null ? "Chưa có vị trí GPS." : DateTimeOffset.UtcNow - lastGps > TimeSpan.FromSeconds(90)
            ? "Vị trí đã cũ · lần cập nhật cuối " + Time(lastGps) : "GPS cập nhật " + Time(lastGps);
    private async Task ReloadAsync()
    {
        if (busy||lifetime==null||disposed) return;
        var epoch=generation;var token=lifetime.Token;busy=true;message.Text="Đang tải kết quả…";
        try { var p=await api.ExecutionAsync(tripId,token);if(!Current(epoch,token))return;if(!writePending)uncertain=false;Render(p);message.Text="Đã tải kết quả thực hiện."; }
        catch (Exception ex) { if(Current(epoch,token))message.Text=TripErrorMessage.From(ex); }
        finally { if(Current(epoch,token))busy=false; }
    }
    private void Evidence(IReadOnlyList<ExecutionFile> files)
    {
        foreach (var file in files)
        {
            var epoch=generation;var token=lifetime!.Token;
            var button = new Button { Content = "Xem ảnh · " + file.Name, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,4) };
            TripDetailUi.Button(button,"Eye24");button.MaxWidth=700;button.ToolTip=file.Name;
            button.Click += async (_,_) =>
            {
                if(!Current(epoch,token))return;
                button.IsEnabled = false;
                try
                {
                    var bytes = await api.ExecutionEvidenceAsync(tripId,file.Id,token);
                    if(!Current(epoch,token))return;
                    using var stream = new MemoryStream(bytes);
                    var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
                    new Window { Owner = Window.GetWindow(this), Title = file.Name, Width = 850, Height = 700,
                        Content = new ScrollViewer { Content = new Image { Source = bitmap, Stretch = System.Windows.Media.Stretch.Uniform } } }.Show();
                }
                catch (Exception ex) { if(Current(epoch,token))message.Text=TripErrorMessage.From(ex); }
                finally { if(Current(epoch,token))button.IsEnabled=true; }
            };
            (renderTarget??body).Children.Add(button);
        }
    }
    private void Render(ExecutionProgress p)
    {
        if(lifetime==null||disposed)return;
        var epoch=generation;var token=lifetime.Token;
        while (body.Children.Count > 3) body.Children.RemoveAt(3);
        lastGps = p.LastGpsAt; workEnded = p.WorkCompletedAt != null || p.Status == "Failed"; GpsLabel();
        renderTarget=TripDetailUi.Section(body,"Mốc thực hiện");
        TripDetailUi.Facts(renderTarget,("Khởi hành",Time(p.DepartedAt)),("Xong điểm khách",Time(p.CustomerCompletedAt)),("Kết thúc công việc",Time(p.WorkCompletedAt)));
        if (p.DepotReturn is { } r)
        {
            renderTarget=TripDetailUi.Section(body,"Về Kho");Text(r.Address);
            TripDetailUi.Facts(renderTarget,("Bắt đầu về",Time(r.StartedAt)),("Dự kiến tới",Time(r.EstimatedAt)),("Đã về thực tế",Time(r.ReturnedAt)));
            if (r.UnavailableReason is { } reason) Text(reason);
        }
        if(p.NextConnection is { } n)
        {
            renderTarget=TripDetailUi.Section(body,"Chuyến tiếp theo");
            Text($"Chuyến tiếp theo {n.TripCode} · {n.Mode switch { "Direct"=>"Nối thẳng", "ViaDepot"=>"Qua Kho", _=>"Từ Kho" }} · Bốc: {Time(n.StartAt)}",true);
            if(n.Issue is not null)Text(n.Issue);
        }
        foreach (var s in p.Stops)
        {
            renderTarget=TripDetailUi.Section(body,s.Kind=="Pickup"?"Điểm lấy hàng":"Điểm giao hàng");Text(s.Address,true);
            TripDetailUi.Facts(renderTarget,("Liên hệ",$"{s.ContactName} · {s.ContactPhone}"),("Đến điểm",Time(s.ArrivedAt)),("Bắt đầu bốc/dỡ",Time(s.ServiceStartedAt)),("Hoàn tất điểm",Time(s.CompletedAt)));
            if (s.SkippedNoCargo) Text("Không có hàng để giao do không lấy được hàng; không ghi nhận ghé điểm.");
            foreach (var c in s.Cargo)
            {
                string Amount(decimal? value)=>value is {} number?TripDetailUi.Number(number):"—";
                Text($"{c.Name} · {c.Code}",true);
                Text($"Kế hoạch: {Amount(c.ExpectedQuantity)} {c.Unit} / {Amount(c.ExpectedWeightKg)} kg · Thực tế: {Amount(c.ActualQuantity)} {c.Unit} / {Amount(c.ActualWeightKg)} kg");
                Text($"Chưa lấy: {Amount(c.ExpectedQuantity-c.CollectedQuantity)} {c.Unit} · Đã lấy chưa giao: {Amount(c.CollectedQuantity-c.DeliveredQuantity)} {c.Unit}");
                if(!string.IsNullOrWhiteSpace(c.Reason))Text("Ghi chú: "+c.Reason);
            }
            Evidence(s.Evidence);
        }
        if(isAdmin&&p.Status=="Failed")AdminRecording(p,epoch,token);
        if (p.Handover is not { } h) return;
        renderTarget=TripDetailUi.Section(body,"Bàn giao công ty");Text(h.Address,true);
        if (h.IsLegacy) Text("Hồ sơ lịch sử thiếu căn cứ địa điểm; cần đối soát riêng, không tự nhận thành bàn giao công ty mới.");
        TripDetailUi.Facts(renderTarget,(p.Status=="Failed"?"Hồ sơ nhận lại hàng":"Đến kho",Time(h.ArrivedAt)),("Bàn giao",Time(h.HandedOverAt)),("Kho xác nhận",Time(h.ConfirmedAt)));
        if(h.RecordedSource=="ADMIN")Text($"Admin {h.RecordedByName} {(h.Status=="Pending"?"chuẩn bị hồ sơ ghi thay":"ghi nhận thay tài xế")} · {Time(h.RecordedAt)} · {h.RecordedReason}. Nhận hàng không xác nhận tài xế đã về Kho.");
        Evidence(h.Evidence);
        var quantities = new List<(CargoActual Item, TextBox Input)>();
        foreach (var row in h.Items)
        {
            var lot = p.Stops.SelectMany(s => s.Cargo).FirstOrDefault(c => c.Id == row.CargoLotId);
            Text($"{lot?.Name ?? row.CargoLotId.ToString()} · đã bàn giao {TripDetailUi.Number(row.Quantity)} {lot?.Unit}. {row.Reason}");
            if (isAdmin && h.Status == "HandedOver" && !h.IsLegacy)
            {
                Text("Số lượng kho thực nhận:"); var q = new TextBox { MaxWidth = 250, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180 };
                renderTarget.Children.Add(q); quantities.Add((row,q));
            }
        }
        if (!isAdmin || h.Status != "HandedOver" || h.IsLegacy) return;
        var confirm = new Button { Content = "Xác nhận lượng kho thực nhận", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,12,0,12) };
        TripDetailUi.Button(confirm,"Checkmark24",true);
        confirm.Click += async (_,_) =>
        {
            if (!Current(epoch,token)||busy||uncertain||writePending) return;
            var items = new List<CargoActual>();
            foreach (var (row,q) in quantities)
            {
                if (!decimal.TryParse(q.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount != row.Quantity)
                { message.Text = "Cần kiểm đếm đúng lượng bàn giao. Chênh lệch được đối soát ngoài hệ thống trước khi xác nhận."; return; }
                items.Add(row with { Quantity = amount });
            }
            if (!confirmWarehouse()||!Current(epoch,token)) return;
            busy = true; confirm.IsEnabled = false;
            writePending=true;
            try { var saved=await api.ConfirmHandoverAsync(tripId,new(p.RowVersion,Guid.NewGuid(),items),token);if(!Current(epoch,token))return;Render(saved);message.Text="Đã xác nhận kho. Lượng này mới được dùng làm nguồn bổ sung."; }
            catch (Exception ex) { if(Current(epoch,token)){uncertain=true;message.Text=TripErrorMessage.From(ex)+" Tải lại trạng thái trước khi thao tác tiếp.";} }
            finally { writePending=false;if(Current(epoch,token)){busy=false;if(!uncertain)confirm.IsEnabled=true;} }
        };
        renderTarget.Children.Add(confirm);
    }
    private void AdminRecording(ExecutionProgress p,int epoch,CancellationToken token)
    {
        if(p.Handover is {Status:not "Pending"}||p.Handover is {IsLegacy:true})return;
        var cargo=p.Stops.SelectMany(s=>s.Cargo).GroupBy(c=>c.Id).Select(g=>g.First())
            .Where(c=>c.CollectedQuantity-c.DeliveredQuantity>0).ToArray();
        if(cargo.Length==0){renderTarget=TripDetailUi.Section(body,"Ghi nhận bàn giao thay tài xế");Text("Không còn hàng đã lấy cần nhận lại; không tạo phiếu bàn giao rỗng.");return;}
        renderTarget=TripDetailUi.Section(body,"Ghi nhận bàn giao thay tài xế");
        Text($"{p.TripCode} · Tài xế lịch sử: {p.PerformedDriverName??"Xem lịch sử phân công"} · Sự cố #{p.FailureIncidentId} (xem tab Kết thúc do sự cố)");
        Text("Chỉ ghi hàng công ty thực tế nhận lại. Không xác nhận tài xế đã về Kho, hoàn thành giao hàng hoặc đóng yêu cầu. Sau ghi nhận cần xác nhận lượng Kho thực nhận.");
        Text("Lý do / ghi chú ghi thay *");var reason=new TextBox{Text=p.Handover?.RecordedReason??"",MaxLength=2000,AcceptsReturn=true,MinHeight=55,TextWrapping=TextWrapping.Wrap};renderTarget.Children.Add(reason);
        var inputs=new List<(ExecutionCargo Cargo,TextBox Quantity)>();
        foreach(var c in cargo)
        {
            Text($"{c.Code} · {c.Name}: đã lấy {c.CollectedQuantity} / đã giao {c.DeliveredQuantity} / phải nhận lại {c.CollectedQuantity-c.DeliveredQuantity} {c.Unit}; {c.CollectedWeightKg-c.DeliveredWeightKg} kg.");
            var q=new TextBox{Text=RedeliveryPresentation.Number(c.CollectedQuantity-c.DeliveredQuantity),MaxWidth=240,HorizontalAlignment=HorizontalAlignment.Left};renderTarget.Children.Add(q);inputs.Add((c,q));
        }
        async Task Write(Button button,bool prepare)
        {
            if(!Current(epoch,token)||busy||uncertain||writePending)return;
            if(string.IsNullOrWhiteSpace(reason.Text)){message.Text="Nhập lý do ghi thay.";return;}
            var items=new List<CargoActual>();
            foreach(var (c,q) in inputs)
            {
                if(!RedeliveryPresentation.TryNumber(q.Text,out var quantity)||quantity!=c.CollectedQuantity-c.DeliveredQuantity)
                {message.Text="Nhập đúng toàn bộ lượng thực tế còn phải bàn giao; chênh lệch xử lý ngoài hệ thống.";return;}
                items.Add(new(c.Id,quantity,0,reason.Text.Trim()));
            }
            if(!prepare&&!(ConfirmAdminRecording?.Invoke()??MessageBox.Show(Window.GetWindow(this),"Xác nhận công ty đã thực tế nhận lại hàng? Thao tác không xác nhận vị trí tài xế.","Ghi nhận thay tài xế",MessageBoxButton.YesNo)==MessageBoxResult.Yes))return;
            if(!Current(epoch,token))return;
            busy=true;writePending=true;button.IsEnabled=false;
            try{var saved=await api.AdminHandoverAsync(tripId,prepare,new(p.RowVersion,Guid.NewGuid(),items,reason.Text.Trim()),token);if(Current(epoch,token)){Render(saved);message.Text=prepare?"Hồ sơ Pending đã sẵn sàng. Tải ảnh thực tế rồi ghi nhận bàn giao.":"Đã ghi nhận thay; tiếp tục xác nhận Kho. Vị trí tài xế không thay đổi.";}}
            catch(Exception e){if(Current(epoch,token)){uncertain=true;message.Text=TripErrorMessage.From(e)+" Tải lại backend để đối chiếu trước khi gửi lại; không tự retry bằng phiên bản mới.";}}
            finally{writePending=false;if(Current(epoch,token))busy=false;}
        }
        if(p.Handover is null)
        {
            var start=new Button{Content="Chuẩn bị hồ sơ nhận hàng",HorizontalAlignment=HorizontalAlignment.Left};
            start.Click+=async(_,_)=>await Write(start,true);renderTarget.Children.Add(start);return;
        }
        var upload=new Button{Content="Tải ảnh nhận hàng thực tế",HorizontalAlignment=HorizontalAlignment.Left};renderTarget.Children.Add(upload);
        upload.Click+=async(_,_)=>
        {
            if(!Current(epoch,token)||busy||uncertain||writePending)return;
            var ownsWrite=false;
            try
            {
                (string Name,string Mime,byte[] Bytes)? file;
                if(AdminEvidencePicker!=null)file=await AdminEvidencePicker();
                else
                {
                    var picker=new Microsoft.Win32.OpenFileDialog{Filter="Ảnh JPG/PNG|*.jpg;*.jpeg;*.png",Multiselect=false};
                    if(picker.ShowDialog(Window.GetWindow(this))!=true)return;
                    var info=new FileInfo(picker.FileName);if(info.Length is <=0 or >5_000_000){message.Text="Ảnh tối đa 5.000.000 byte.";return;}
                    file=(info.Name,info.Extension.Equals(".png",StringComparison.OrdinalIgnoreCase)?"image/png":"image/jpeg",await File.ReadAllBytesAsync(info.FullName,token));
                }
                if(file is not {} selected)return;
                if(!Current(epoch,token))return;
                busy=true;writePending=true;ownsWrite=true;upload.IsEnabled=false;
                await api.AdminHandoverEvidenceAsync(tripId,selected.Name,selected.Mime,selected.Bytes,token);
                var saved=await api.ExecutionAsync(tripId,token);if(Current(epoch,token)){Render(saved);message.Text="Đã tải ảnh. Kiểm tra và xác nhận ghi nhận bàn giao.";}
            }
            catch(Exception e){if(Current(epoch,token)){uncertain=true;message.Text=TripErrorMessage.From(e)+" Tải lại backend trước khi gửi tiếp.";}}
            finally{if(ownsWrite){writePending=false;if(Current(epoch,token))busy=false;}}
        };
        var record=new Button{Content="Xác nhận ghi nhận bàn giao thay tài xế",HorizontalAlignment=HorizontalAlignment.Left,IsEnabled=p.Handover.Evidence.Count>0};
        record.Click+=async(_,_)=>await Write(record,false);renderTarget.Children.Add(record);
    }
}
