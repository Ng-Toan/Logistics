using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.Trips;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Views.Tracking;

public sealed class SimulationMonitoringView : UserControl
{
    private readonly ISimulationMonitoringClient api;
    private readonly IAuthenticationSession session;
    private readonly MapTileOptions tiles;
    private readonly Func<RealtimeTrackingClient>? realtimeFactory;
    private readonly SimulationMonitorState state;
    private readonly Grid canvas=new(), left=new(),right=new();
    private readonly ColumnDefinition leftColumn=new(){Width=new(290)},rightColumn=new(){Width=new(0)};
    private readonly ListBox drivers=new(){BorderThickness=new(0),Margin=new(8),HorizontalContentAlignment=HorizontalAlignment.Stretch};
    private readonly StackPanel detail=new(){Margin=new(16)},toolbar=new(){Orientation=Orientation.Horizontal};
    private readonly TextBlock status=new(){Text="Đang lấy capability…",Margin=new(12,4,12,4),TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock mapStatus=new(){TextWrapping=TextWrapping.Wrap,Margin=new(12,4,12,4)};
    private readonly FluentSearchBox search = new()
    {
        Width = 260, Height = 36, VerticalContentAlignment = VerticalAlignment.Center,
        PlaceholderText = "Tên hoặc mã tài xế, mã chuyến", ClearButtonEnabled = true
    };
    private readonly Dictionary<string,Button> filters=[];
    private readonly Dictionary<string,TextBlock> filterCounts=[];
    private readonly Button follow=new(){Content="Bám theo tài xế"};
    private DispatcherTimer? poll,age;
    private CancellationTokenSource? lifetime,selection;
    private CancellationTokenSource? evidenceContext;
    private EvidenceContext? evidenceIdentity;
    private sealed record EvidenceContext(long DriverId,long? TripId,string Context,DateTimeOffset? StartedAt)
    {
        public static EvidenceContext From(SimulationDriver row)=>new(row.DriverId,row.TripId,row.Context,row.ContextStartedAt);
    }
    private RealtimeTrackingClient? realtime;
    private WebView2CompositionControl? browser;
    private MapBrowserHost? map;
    private SimulationDetail? selectedDetail;
    private TextBlock? detailGps;
    private bool loading,listRendering,following,enabled,initialFit;
    private long selectionRevision,routeRevision,focusRevision,fitRevision;
    private string? routeFingerprint;
    public event Action<long>? OpenTripRequested;
    public SimulationMonitorState State=>state;

    public SimulationMonitoringView(ISimulationMonitoringClient api,IAuthenticationSession session,MapTileOptions tiles,
        Func<RealtimeTrackingClient>? realtimeFactory=null,TimeProvider? clock=null)
    {
        this.api=api;this.session=session;this.tiles=tiles;this.realtimeFactory=realtimeFactory;state=new(clock??TimeProvider.System);
        Resources.MergedDictionaries.Add(new global::Wpf.Ui.Markup.ThemesDictionary { Theme = global::Wpf.Ui.Appearance.ApplicationTheme.Light });
        Resources.MergedDictionaries.Add(new global::Wpf.Ui.Markup.ControlsDictionary());
        Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/Resources/FluentWorkspace.xaml")});
        search.SetResourceReference(StyleProperty, typeof(global::Wpf.Ui.Controls.TextBox));
        follow.SetResourceReference(StyleProperty,"WorkspaceToolbarButton");
        follow.Tag=global::Wpf.Ui.Controls.SymbolRegular.MyLocation24;
        follow.MinHeight=38;follow.Padding=new(12,0,12,0);follow.Margin=new(0,0,8,6);
        var root=new Grid{Background=new SolidColorBrush(Color.FromRgb(245,247,251))};Content=root;
        ScrollViewer.SetHorizontalScrollBarVisibility(drivers,ScrollBarVisibility.Disabled);
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var top=new StackPanel{Margin=new(14,6,14,0)};root.Children.Add(top);
        var statusFilters=new WrapPanel{Margin=new(0,0,0,4)};top.Children.Add(statusFilters);
        statusFilters.Children.Add(new TextBlock{Text="MÔ PHỎNG · Giám sát mô phỏng",FontSize=18,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,14,0)});
        foreach(var (key,label,icon,accent,tint) in new[]{
            ("All","Tất cả","TextBulletList24","#2563EB","#EFF6FF"),
            ("Moving","Đang di chuyển","VehicleTruck24","#16804A","#ECFDF3"),
            ("Processing","Đang xử lý tại điểm","Box24","#087DA5","#ECF9FF"),
            ("Handover","Cần bàn giao Kho","Warning24","#B56808","#FFF7E8"),
            ("Stale","GPS quá cũ","WifiWarning24","#BF3038","#FFF0F1")})
        {
            var b=StatusChip(key,label,icon,accent,tint);
            b.Click += (_, _) =>
            {
                leftColumn.Width = key == "All" && state.Filter == "All" && leftColumn.Width.Value > 0
                    ? new GridLength(0) : new GridLength(290);
                state.Filter = key;
                RenderRows();
            };
            filters[key]=b;statusFilters.Children.Add(b);
        }
        var controls=new WrapPanel{VerticalAlignment=VerticalAlignment.Bottom};top.Children.Add(controls);
        var searchField=new StackPanel{Margin=new(0,0,16,6)};controls.Children.Add(searchField);
        searchField.Children.Add(new TextBlock{Text="Tìm tài xế / chuyến",Margin=new(0,0,0,3),FontSize=12});
        System.Windows.Automation.AutomationProperties.SetName(search,"Tìm tên/mã tài xế hoặc mã chuyến");
        searchField.Children.Add(search);search.TextChanged+=(_,_)=>{state.Search=search.Text;RenderRows();};
        var actions=new WrapPanel{VerticalAlignment=VerticalAlignment.Bottom};controls.Children.Add(actions);
        actions.Children.Add(Button("Làm mới",async()=>await RefreshAsync(),global::Wpf.Ui.Controls.SymbolRegular.ArrowClockwise24));actions.Children.Add(Button("Xem tất cả",()=>{following=false;FollowLabel();fitRevision++;RenderMap();},global::Wpf.Ui.Controls.SymbolRegular.Map24));
        follow.Click+=(_,_)=>{following=!following&&state.Selected?.Position!=null;focusRevision++;FollowLabel();RenderMap();};actions.Children.Add(follow);
        actions.Children.Add(Button("Danh sách",()=>{leftColumn.Width=leftColumn.Width.Value==0?new(290):new(0);RenderMap();},global::Wpf.Ui.Controls.SymbolRegular.TextBulletList24));
        actions.Children.Add(Button("Chi tiết",()=>{rightColumn.Width=rightColumn.Width.Value==0?new(360):new(0);focusRevision++;RenderMap();},global::Wpf.Ui.Controls.SymbolRegular.PanelRight24));
        var info=new WrapPanel();info.Children.Add(status);info.Children.Add(mapStatus);root.Children.Add(info);Grid.SetRow(info,2);
        canvas.ColumnDefinitions.Add(leftColumn);canvas.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});canvas.ColumnDefinitions.Add(rightColumn);
        Grid.SetRow(canvas,1);root.Children.Add(canvas);canvas.Children.Add(left);left.Children.Add(drivers);
        Grid.SetColumn(right,2);canvas.Children.Add(right);right.Background=Brushes.White;
        right.Children.Add(new ScrollViewer{Content=detail,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        drivers.SelectionChanged+=async(_,_)=>{if(!listRendering&&drivers.SelectedItem is ListBoxItem item&&item.Tag is long id)await SelectAsync(id);};
        Loaded+=async(_,_)=>await StartAsync();Unloaded+=async(_,_)=>await StopAsync();
    }
    private static Button Button(string text,Action action,global::Wpf.Ui.Controls.SymbolRegular? icon=null){var b=new Button{Content=text,Tag=icon,MinHeight=38,Padding=new(12,0,12,0),Margin=new(0,0,8,6)};b.SetResourceReference(StyleProperty,"WorkspaceToolbarButton");b.Click+=(_,_)=>action();return b;}
    private Button StatusChip(string key,string label,string symbol,string accent,string tint)
    {
        var color=(Brush)new BrushConverter().ConvertFromString(accent)!;
        var content=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var icon=new global::Wpf.Ui.Controls.SymbolIcon{Symbol=Enum.TryParse<global::Wpf.Ui.Controls.SymbolRegular>(symbol,out var parsed)?parsed:global::Wpf.Ui.Controls.SymbolRegular.Location24,FontSize=16,Foreground=color,Margin=new(0,0,7,0)};
        var count=new TextBlock{Text="0",Foreground=Brushes.White,FontWeight=FontWeights.SemiBold,FontSize=11,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        content.Children.Add(icon);content.Children.Add(new TextBlock{Text=label,FontSize=12,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});
        content.Children.Add(new Border{Background=color,CornerRadius=new(8),MinWidth=19,Height=19,Padding=new(5,0,5,0),Margin=new(7,0,0,0),Child=count});
        var b=new Button{Content=content,Foreground=color,Background=(Brush)new BrushConverter().ConvertFromString(tint)!,BorderBrush=color,BorderThickness=new(1),Padding=new(10,7,10,7),Margin=new(3),MinHeight=36,ToolTip=label+" · số tài xế trong toàn phạm vi giám sát"};
        b.SetResourceReference(StyleProperty,"SimulationStatusChip");filterCounts[key]=count;
        System.Windows.Automation.AutomationProperties.SetName(b,label+" · 0");
        return b;
    }
    private void FollowLabel()=>follow.Content=following?"Bám theo: bật":"Bám theo: tắt";
    public async Task StartAsync()
    {
        if(lifetime!=null)return;lifetime=new();initialFit=false;var token=lifetime.Token;
        age=new DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};age.Tick+=(_,_)=>{if(enabled)RenderRows();};age.Start();
        await RefreshAsync();
    }
    public async Task StopAsync()
    {
        enabled=false;poll?.Stop();age?.Stop();poll=null;age=null;
        lifetime?.Cancel();selection?.Cancel();lifetime?.Dispose();lifetime=null;selection?.Dispose();selection=null;selectionRevision++;
        SetEvidenceContext(null);
        if(realtime!=null){realtime.LocationReceived-=OnLocation;realtime.ConnectionChanged-=OnConnection;await realtime.DisposeAsync();realtime=null;}
        DisposeMap();
        loading = false;
    }
    private void DisposeMap()
    {
        if (browser != null) canvas.Children.Remove(browser);
        if (map != null) map.Dispose();
        else browser?.Dispose();
        map = null;
        browser = null;
    }

    private async Task InitializeMapAsync(CancellationToken token)
    {
        try
        {
            // Composition lets WPF render the profile overlay over the map. The capture surface must stay nonzero.
            browser = new WebView2CompositionControl { MinWidth = 1, MinHeight = 1 };
            Grid.SetColumn(browser, 1);
            canvas.Children.Add(browser);
            map = new MapBrowserHost(browser, tiles, text => mapStatus.Text = text, _ => { },
                text => mapStatus.Text = text, OnMapMessage);
            browser.ApplyTemplate();
            await map.InitializeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            DisposeMap();
            mapStatus.Text = "Không khởi tạo được bản đồ. Bấm Làm mới để thử lại.";
        }
    }
    private async Task DisableAsync(string reason)
    {await StopAsync();state.Clear();drivers.Items.Clear();detail.Children.Clear();status.Text=reason;}
    public async Task RefreshAsync()
    {
        if(loading||lifetime==null)return;loading=true;var token=lifetime.Token;
        try
        {
            if(!session.IsAuthenticated||session.Role!="Admin"){await DisableAsync("Quyền Admin đã kết thúc. Quay về Tổng quan hoặc đăng nhập lại.");return;}
            if(!(await api.CapabilityAsync(token)).Enabled){await DisableAsync("Tính năng Giám sát mô phỏng đã tắt. Quay về Tổng quan.");return;}
            var snapshot=await api.SnapshotAsync(token);if(token.IsCancellationRequested)return;
            enabled=true;state.Snapshot(snapshot);status.Text=$"Phạm vi: {state.Drivers.Count} tài xế · Đồng bộ {Time(snapshot.ReadAt)} · GPS độc lập trạng thái công việc";
            SetEvidenceContext(state.Selected);
            if(state.SelectedId==null){selectedDetail=null;routeFingerprint=null;detail.Children.Clear();routeRevision++;}
            RenderRows();
            if (browser == null)
            {
                await InitializeMapAsync(token);
                if (token.IsCancellationRequested) return;
                RenderMap();
            }
            if(poll==null){poll=new DispatcherTimer{Interval=TimeSpan.FromSeconds(15)};poll.Tick+=async(_,_)=>await RefreshAsync();poll.Start();}
            if(realtime==null&&realtimeFactory!=null){realtime=realtimeFactory();realtime.LocationReceived+=OnLocation;realtime.ConnectionChanged+=OnConnection;}
            if(realtime!=null)try{await realtime.MonitorTripsAsync(state.Drivers.Where(d=>d.TripId!=null).Select(d=>d.TripId!.Value),token);}catch{mapStatus.Text="Mất kết nối realtime; đang đồng bộ đọc mỗi 15 giây.";}
            if(state.SelectedId is {} id)await LoadDetailAsync(id);
        }
        catch(OperationCanceledException){}
        catch(AuthenticationApiException e) when(e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {if(!token.IsCancellationRequested)await DisableAsync("Tính năng đã tắt hoặc phiên không còn quyền. Quay về Tổng quan.");}
        catch{if(!token.IsCancellationRequested)status.Text="Lỗi tải danh sách. Dữ liệu cuối được giữ, chưa xác nhận là mới. Bấm Làm mới để thử lại.";}
        finally{if(!token.IsCancellationRequested)loading=false;}
    }
    private void OnConnection(string message)=>Dispatcher.InvokeAsync(()=>{if(!enabled)return;mapStatus.Text=message;if(message.Contains("kết nối lại"))_ = RefreshAsync();});
    private void OnLocation(DriverLocationUpdated e)=>Dispatcher.InvokeAsync(()=>{if(enabled&&state.Location(e))RenderRows();});
    public async Task SelectAsync(long driver)
    {if(state.SelectedId!=driver)SetEvidenceContext(null);state.SelectedId=driver;SetEvidenceContext(state.Selected);selectedDetail=null;routeFingerprint=null;routeRevision++;rightColumn.Width=new(360);focusRevision++;RenderRows();await LoadDetailAsync(driver);}
    private void SetEvidenceContext(SimulationDriver? row)
    {
        var identity=row==null?null:EvidenceContext.From(row);
        if(identity==evidenceIdentity)return;
        evidenceContext?.Cancel();evidenceContext?.Dispose();evidenceContext=null;evidenceIdentity=null;
        if(identity!=null&&lifetime!=null){evidenceIdentity=identity;evidenceContext=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);}
    }
    private async Task LoadDetailAsync(long id)
    {
        if(lifetime==null)return;selection?.Cancel();selection?.Dispose();selection=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var request=selection;var token=request.Token;var rev=++selectionRevision;
        detail.Children.Clear();Text("Đang tải chi tiết…");
        try
        {
            var loaded=await api.DetailAsync(id,token);
            if(token.IsCancellationRequested||rev!=selectionRevision||state.SelectedId!=id)return;
            if(loaded.Driver.DriverId!=id||state.Selected is {} current&&EvidenceContext.From(current)!=EvidenceContext.From(loaded.Driver))return;
            SetEvidenceContext(loaded.Driver);
            selectedDetail=loaded;
            var fingerprint=loaded.Driver.TripId+":"+loaded.Segment?.RouteFingerprint;
            if(fingerprint!=routeFingerprint){routeFingerprint=fingerprint;routeRevision++;}
            RenderDetail(loaded);RenderMap();
        }
        catch(OperationCanceledException){}
        catch(AuthenticationApiException e) when(e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized){if(!token.IsCancellationRequested)await DisableAsync("Tính năng đã tắt hoặc phiên không còn quyền.");}
        catch{if(!token.IsCancellationRequested&&rev==selectionRevision){selectedDetail=null;routeFingerprint=null;routeRevision++;detail.Children.Clear();Text("Không tải được chi tiết; dữ liệu chưa được xác nhận mới. Bấm Làm mới để thử lại.");RenderMap();}}
        finally{if(ReferenceEquals(selection,request))selection=null;request.Dispose();}
    }
    private void Text(string text,bool heading=false)=>detail.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,7,0,5),FontSize=heading?16:13,FontWeight=heading?FontWeights.SemiBold:FontWeights.Normal});
    private static string Time(DateTimeOffset? t)=>t?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss")??"—";
    private void RenderRows()
    {
        listRendering=true;drivers.Items.Clear();
        foreach(var d in state.Visible){var item=new ListBoxItem{Tag=d.DriverId,Padding=new(10),Content=new TextBlock{Text=$"{d.Name} · {d.DriverCode}\n{d.VehicleType??"Chưa có loại xe"}\n{d.TripCode??"Cần đối chiếu"} · {d.Description}\nMô phỏng · {state.Freshness(d)}\nĐo: {Time(d.Position?.RecordedAt)}",TextWrapping=TextWrapping.Wrap}};drivers.Items.Add(item);if(state.SelectedId==d.DriverId)drivers.SelectedItem=item;}
        foreach(var (key,b) in filters){var label=key switch{"All"=>"Tất cả","Moving"=>"Đang di chuyển","Processing"=>"Đang xử lý tại điểm","Handover"=>"Cần bàn giao Kho",_=>"GPS quá cũ"};var count=state.Drivers.Count(d=>key=="All"||key=="Stale"&&state.IsStale(d)||key!="Stale"&&d.WorkState==key);filterCounts[key].Text=count.ToString();b.BorderThickness=new(state.Filter==key?2:1);System.Windows.Automation.AutomationProperties.SetName(b,$"{label} · {count}");System.Windows.Automation.AutomationProperties.SetItemStatus(b,state.Filter==key?"Đang chọn":"Chưa chọn");}
        if(state.Drivers.Count==0)status.Text="Chưa có tài xế trong phạm vi công việc được giám sát.";
        else if(state.Visible.Count==0)status.Text="Không có kết quả theo bộ lọc; bộ đếm tính trên toàn phạm vi giám sát.";
        if(detailGps!=null&&selectedDetail?.Driver.DriverId==state.SelectedId&&state.Selected is {} row)detailGps.Text=GpsDescription(row);
        listRendering=false;RenderMap();
    }
    private void RenderDetail(SimulationDetail d)
    {
        detail.Children.Clear();Text($"{d.Driver.Name} · {d.Driver.DriverCode}",true);Text(d.Driver.VehicleType??"Chưa có loại xe");
        Text($"{d.Driver.TripCode} · Yêu cầu {d.RequestCode}",true);Text(d.Driver.Description);
        detailGps=new TextBlock{Text=GpsDescription(state.Selected??d.Driver),TextWrapping=TextWrapping.Wrap,Margin=new(0,7,0,5)};detail.Children.Add(detailGps);
        if(d.RouteIssue!=null)Text(d.RouteIssue);
        if(d.Progress is not {} p)return;
        Text($"Khách thuê: {p.Customer} · {p.Status}");Text($"KẾ HOẠCH: {Time(p.PlannedStartAt)} → {Time(p.PlannedCompletionAt)}\nTHỰC TẾ: Khởi hành {Time(p.DepartedAt)} · Xong điểm khách {Time(p.CustomerCompletedAt)} · Kết thúc {Time(p.WorkCompletedAt)}");
        foreach(var s in p.Stops){Text($"{(s.Kind=="Pickup"?"Lấy":"Giao")} · {s.Address}",true);Text(s.SkippedNoCargo?"Không có hàng để giao — không ghi nhận đã tới":$"{StopStatus(s)}\nĐến {Time(s.ArrivedAt)} · Bốc/dỡ {Time(s.ServiceStartedAt)} · Kết quả {Time(s.CompletedAt)}");Evidence(d.Driver,p.TripId,s.Evidence);}
        Text("Hàng hóa — mỗi lô một lần",true);
        foreach(var c in p.Stops.SelectMany(s=>s.Cargo).DistinctBy(c=>c.Id))Text($"{c.Code} · {c.Name}\nDự kiến {c.ExpectedQuantity} {c.Unit} / {c.ExpectedWeightKg} kg\nĐã lấy {c.CollectedQuantity} / {c.CollectedWeightKg} kg; đã giao {c.DeliveredQuantity} / {c.DeliveredWeightKg} kg\nChưa lấy {c.ExpectedQuantity-c.CollectedQuantity} {c.Unit}; đã lấy chưa giao {c.CollectedQuantity-c.DeliveredQuantity} {c.Unit} / {c.CollectedWeightKg-c.DeliveredWeightKg} kg");
        if(p.Handover is {} h){Text("Bàn giao công ty",true);Text($"{h.Address} · Đến {Time(h.ArrivedAt)}\nTài xế bàn giao {Time(h.HandedOverAt)} · Kho xác nhận {Time(h.ConfirmedAt)}");foreach(var c in h.Items)Text($"Lô {c.CargoLotId}: {c.Quantity} · {c.Reason}");Evidence(d.Driver,p.TripId,h.Evidence);}
        if(p.DepotReturn is {} r)Text($"Về Kho: bắt đầu {Time(r.StartedAt)}\nETA (dự kiến) {Time(r.EstimatedAt)} · Đã xác nhận về {Time(r.ReturnedAt)}");
        if(p.NextConnection is {} n)Text($"Chuyến tiếp theo {n.TripCode} · {n.Mode}\n{n.PickupAddress} · Kế hoạch {Time(n.StartAt)}\n{n.Issue}",true);
        detail.Children.Add(Button("Mở chi tiết chuyến",()=>OpenTripRequested?.Invoke(p.TripId)));
    }
    private static string StopStatus(ExecutionStop s)=>s.Status switch{"Completed"=>"Đã ghi đủ","Partial"=>"Đã ghi một phần","Failed"=>"Thất bại",_=>s.ServiceStartedAt!=null?"Đang xử lý":s.ArrivedAt!=null?"Đã đến":"Chưa đến"};
    private string GpsDescription(SimulationDriver row)=>$"Nguồn Mô phỏng · {state.Freshness(row)}\nĐo {Time(row.Position?.RecordedAt)}\nBackend nhận {Time(row.Position?.ReceivedAt)} · Chính xác {row.Position?.AccuracyMeters?.ToString()??"—"} m";
    private bool IsEvidenceCurrent(SimulationDriver row,CancellationTokenSource scope,CancellationToken token)=>
        !token.IsCancellationRequested&&lifetime!=null&&session.IsAuthenticated&&session.Role=="Admin"
        &&ReferenceEquals(evidenceContext,scope)&&evidenceIdentity==EvidenceContext.From(row)
        &&state.SelectedId==row.DriverId&&state.Selected is {} current&&EvidenceContext.From(current)==EvidenceContext.From(row);
    private async Task LoadEvidenceAsync(SimulationDriver row,long trip,long file,Action<byte[]> consume)
    {
        var scope=evidenceContext;
        if(scope==null)return;
        var token=scope.Token;
        if(!IsEvidenceCurrent(row,scope,token)||row.TripId!=trip)return;
        try
        {
            var bytes=await api.EvidenceAsync(row.DriverId,trip,file,token);
            if(IsEvidenceCurrent(row,scope,token))consume(bytes);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(AuthenticationApiException e) when(e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {if(IsEvidenceCurrent(row,scope,token))await DisableAsync("Tính năng đã tắt hoặc phiên không còn quyền.");}
        catch{if(IsEvidenceCurrent(row,scope,token))Text("Không tải được bằng chứng này. Các dữ liệu khác vẫn được giữ. Bấm Xem / tải để thử lại.");}
    }
    private void Evidence(SimulationDriver row,long trip,IReadOnlyList<ExecutionFile> files)
    {
        foreach(var file in files)detail.Children.Add(Button("Xem / tải · "+file.Name,async()=>await LoadEvidenceAsync(row,trip,file.Id,bytes=>{
                using var stream=new MemoryStream(bytes);var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.StreamSource=stream;bitmap.EndInit();bitmap.Freeze();
                var body=new DockPanel();var save=Button("Lưu ảnh",()=>{var dialog=new Microsoft.Win32.SaveFileDialog{FileName=Path.GetFileName(file.Name),Filter="Image|*.png;*.jpg;*.jpeg"};if(dialog.ShowDialog()==true)File.WriteAllBytes(dialog.FileName,bytes);});DockPanel.SetDock(save,Dock.Top);body.Children.Add(save);body.Children.Add(new Image{Source=bitmap,Stretch=Stretch.Uniform});
                new Window{Owner=Window.GetWindow(this),Title=file.Name,Width=800,Height=650,Content=body}.Show();
        })));
    }
    private static Guid MarkerId(long id,bool stop=false){var bytes=new byte[16];BitConverter.GetBytes(id).CopyTo(bytes,0);bytes[15]=(byte)(stop?2:1);return new(bytes);}
    private void RenderMap()
    {
        if(map==null)return;
        var points=state.Visible.Where(d=>d.Position!=null).Select(d=>new MapRenderPoint(MarkerId(d.DriverId),d.Name,d.DriverCode,d.TripCode,"Simulated",(double)d.Position!.Latitude,(double)d.Position.Longitude,"Driver",state.Freshness(d),d.DriverId==state.SelectedId)).ToList();
        if(!initialFit&&points.Count>0){initialFit=true;fitRevision++;}
        var selected=selectedDetail is {} loaded&&loaded.Driver.DriverId==state.SelectedId&&state.Selected is {} current&&loaded.Driver.TripId==current.TripId&&loaded.Driver.Context==current.Context
            &&state.Visible.Any(d=>d.DriverId==state.SelectedId)?loaded:null;
        if(selected?.Progress is {} p){foreach(var s in p.Stops)points.Add(new(MarkerId(s.Id,true),s.Kind=="Pickup"?"Điểm lấy":"Điểm giao",s.Address,s.Address,"Backend",(double)s.Latitude,(double)s.Longitude,s.Kind,StopStatus(s),false));
            var lat=p.DepotReturn?.Latitude??p.Handover?.Latitude??p.CompanyLatitude;var lon=p.DepotReturn?.Longitude??p.Handover?.Longitude??p.CompanyLongitude;
            if(lat!=null&&lon!=null)points.Add(new(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),"Công ty / Kho",p.CompanyAddress,p.CompanyAddress,"Verified",(double)lat,(double)lon,"Depot","Địa điểm đã xác minh",false));}
        var geometry=selected?.Segment is {} segment?new Logistics.Contracts.Geospatial.LineStringDto("LineString",segment.Geometry.Select(p=>new[]{(double)p.Longitude,(double)p.Latitude}).ToArray()):null;
        map.SetSnapshot(new(false,points.ToArray(),null,geometry,routeRevision,state.SelectedId is {} id?MarkerId(id):null,focusRevision,SimulationMode:true,FitRevision:fitRevision,Follow:following));
    }
    private void OnMapMessage(string json)
    {
        try{using var d=JsonDocument.Parse(json);if(d.RootElement.GetProperty("type").GetString()=="simulation-pan"){following=false;FollowLabel();return;}
            if(MapInteractionMessage.TryParse(MapTileOptions.Origin+"/index.html",json,out _,out var id)&&id!=null){var row=state.Drivers.SingleOrDefault(d=>MarkerId(d.DriverId)==id);if(row!=null)_=SelectAsync(row.DriverId);}}
        catch(JsonException){}
    }
}
