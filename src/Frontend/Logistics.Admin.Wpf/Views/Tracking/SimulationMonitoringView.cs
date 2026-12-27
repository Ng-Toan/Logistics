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
    private readonly ListBox drivers = new()
    {
        BorderThickness = new(0),
        Background = Brushes.Transparent,
        Margin = new(8, 6, 6, 8),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly StackPanel detail = new() { Margin = new(14) };
    private readonly StackPanel toolbar = new() { Orientation = Orientation.Horizontal };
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
        Grid.SetRow(canvas,1);root.Children.Add(canvas);
        left.Background = new SolidColorBrush(Color.FromRgb(245, 247, 251));
        left.Children.Add(drivers);
        canvas.Children.Add(left);
        ApplyDriverListItemStyle();
        Grid.SetColumn(right,2);canvas.Children.Add(right);
        right.Background = new SolidColorBrush(Color.FromRgb(245, 247, 251));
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
    private void OnConnection(string message)=>Dispatcher.InvokeAsync(()=>{if(!enabled)return;mapStatus.Text=message;if(ShouldRefreshOnConnectionMessage(message))_ = RefreshAsync();});
    internal static bool ShouldRefreshOnConnectionMessage(string? message) =>
        !string.IsNullOrEmpty(message) && message.StartsWith("Đã kết nối lại", StringComparison.Ordinal);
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
    private static string ShortTime(DateTimeOffset? t) => t?.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm") ?? "";
    private static Brush BrushOf(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private enum MilestoneState { Done, Active, Failed, Pending }
    private sealed record TimelineMilestone(string Title, string Subtitle, string? TimeText, MilestoneState State);

    private void ApplyDriverListItemStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.MarginProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));

        var template = new ControlTemplate(typeof(ListBoxItem));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        template.VisualTree = presenter;
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        drivers.ItemContainerStyle = style;
    }

    private static Border MakeBadge(string text, string bgHex, string borderHex, string fgHex, double fontSize = 11) => new()
    {
        Background = BrushOf(bgHex),
        BorderBrush = BrushOf(borderHex),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(7, 2, 7, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(fgHex)
        }
    };

    private static (string Label, string Bg, string Border, string Fg) TripStatusBadge(string status) => status switch
    {
        "Assigned" => ("Chờ khởi hành", "#F3E8FF", "#D8B4FE", "#5B21B6"),
        "InProgress" => ("Đang thực hiện", "#DBEAFE", "#93C5FD", "#1D4ED8"),
        "AwaitingReconciliation" => ("Chờ đối soát", "#FEF3C7", "#FCD34D", "#92400E"),
        "Completed" => ("Đã hoàn thành", "#DCFCE7", "#86EFAC", "#166534"),
        "Failed" => ("Giao thất bại", "#FEE2E2", "#FCA5A5", "#991B1B"),
        "Paused" => ("Tạm dừng", "#F1F5F9", "#CBD5E1", "#475569"),
        _ => (status, "#F1F5F9", "#CBD5E1", "#475569")
    };

    private (string Label, string Bg, string Border, string Fg) GpsBadge(SimulationDriver d)
    {
        if (d.Position is null)
        {
            return ("Chưa có", "#F1F5F9", "#CBD5E1", "#475569");
        }
        if (state.IsStale(d))
        {
            return ("Cũ", "#FEE2E2", "#FCA5A5", "#991B1B");
        }
        return ("Mới", "#DCFCE7", "#86EFAC", "#166534");
    }

    private UIElement BuildDriverCard(SimulationDriver d, bool selected)
    {
        var gps = GpsBadge(d);
        var card = new Border
        {
            Background = selected ? BrushOf("#EFF6FF") : Brushes.White,
            BorderBrush = selected ? BrushOf("#2563EB") : BrushOf("#DCE5F0"),
            BorderThickness = new Thickness(selected ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var stack = new StackPanel();

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBlock = new TextBlock
        {
            Text = d.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("#172033"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var badge = MakeBadge(gps.Label, gps.Bg, gps.Border, gps.Fg, 11);
        Grid.SetColumn(badge, 1);
        topRow.Children.Add(nameBlock);
        topRow.Children.Add(badge);
        stack.Children.Add(topRow);

        var tripVehicle = string.Join(" · ",
            new[] { d.TripCode, d.VehicleType }.Where(s => !string.IsNullOrWhiteSpace(s)));
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(tripVehicle) ? d.DriverCode : tripVehicle,
            FontSize = 12,
            Foreground = BrushOf("#475569"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 2)
        });

        var stateColor = d.WorkState is "Moving" or "Processing" ? "#2563EB" : "#475569";
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(d.Description) ? "Chưa có điểm hiện tại" : d.Description,
            FontSize = 12,
            Foreground = BrushOf(stateColor),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        card.Child = stack;
        return card;
    }

    private void RenderRows()
    {
        listRendering = true;
        drivers.Items.Clear();
        foreach (var d in state.Visible)
        {
            var isSelected = state.SelectedId == d.DriverId;
            var item = new ListBoxItem
            {
                Tag = d.DriverId,
                Content = BuildDriverCard(d, isSelected)
            };
            System.Windows.Automation.AutomationProperties.SetName(
                item,
                $"{d.Name} · {d.DriverCode} · {d.TripCode ?? "Chưa có chuyến"} · {state.Freshness(d)}");
            drivers.Items.Add(item);
            if (isSelected)
            {
                drivers.SelectedItem = item;
            }
        }
        foreach (var (key, b) in filters)
        {
            var label = key switch
            {
                "All" => "Tất cả",
                "Moving" => "Đang di chuyển",
                "Processing" => "Đang xử lý tại điểm",
                "Handover" => "Cần bàn giao Kho",
                _ => "GPS quá cũ"
            };
            var count = state.Drivers.Count(d => key == "All" || (key == "Stale" && state.IsStale(d)) || (key != "Stale" && d.WorkState == key));
            filterCounts[key].Text = count.ToString();
            b.BorderThickness = new(state.Filter == key ? 2 : 1);
            System.Windows.Automation.AutomationProperties.SetName(b, $"{label} · {count}");
            System.Windows.Automation.AutomationProperties.SetItemStatus(b, state.Filter == key ? "Đang chọn" : "Chưa chọn");
        }
        if (state.Drivers.Count == 0)
        {
            status.Text = "Chưa có tài xế trong phạm vi công việc được giám sát.";
        }
        else if (state.Visible.Count == 0)
        {
            status.Text = "Không có kết quả theo bộ lọc; bộ đếm tính trên toàn phạm vi giám sát.";
        }
        if (detailGps != null && selectedDetail?.Driver.DriverId == state.SelectedId && state.Selected is {} row)
        {
            detailGps.Text = GpsDescription(row);
        }
        listRendering = false;
        RenderMap();
    }

    private static List<TimelineMilestone> BuildMilestones(ExecutionProgress p)
    {
        var items = new List<TimelineMilestone>();

        // 1. Khởi hành
        if (p.DepartedAt != null)
        {
            items.Add(new("Khởi hành", "Đã khởi hành", ShortTime(p.DepartedAt), MilestoneState.Done));
        }
        else if (p.Status == "Assigned")
        {
            items.Add(new("Khởi hành", "Chờ khởi hành", null, MilestoneState.Active));
        }
        else if (p.Status == "Failed")
        {
            items.Add(new("Khởi hành", "Chưa khởi hành", null, MilestoneState.Failed));
        }
        else
        {
            items.Add(new("Khởi hành", "Chưa khởi hành", null, MilestoneState.Pending));
        }

        // 2. Các điểm lấy / giao
        var pickupIdx = 0;
        var deliveryIdx = 0;
        var firstUnfinishedIdx = -1;
        for (var i = 0; i < p.Stops.Count; i++)
        {
            if (p.Stops[i].Status is not ("Completed" or "Partial" or "Failed"))
            {
                firstUnfinishedIdx = i;
                break;
            }
        }

        for (var i = 0; i < p.Stops.Count; i++)
        {
            var s = p.Stops[i];
            var prefix = s.Kind == "Pickup" ? $"Lấy {++pickupIdx}" : $"Giao {++deliveryIdx}";
            var title = $"{prefix} · {s.Address}";

            if (s.SkippedNoCargo)
            {
                items.Add(new(title, "Không có hàng để giao", ShortTime(s.CompletedAt), s.CompletedAt != null ? MilestoneState.Done : MilestoneState.Pending));
                continue;
            }

            switch (s.Status)
            {
                case "Completed":
                    items.Add(new(title, "Đã xong", ShortTime(s.CompletedAt), MilestoneState.Done));
                    break;
                case "Partial":
                    items.Add(new(title, "Một phần", ShortTime(s.CompletedAt), MilestoneState.Done));
                    break;
                case "Failed":
                    items.Add(new(title, "Thất bại", ShortTime(s.CompletedAt), MilestoneState.Failed));
                    break;
                default:
                    if (s.ServiceStartedAt != null)
                    {
                        items.Add(new(title, "Đang bốc/dỡ", ShortTime(s.ServiceStartedAt), MilestoneState.Active));
                    }
                    else if (s.ArrivedAt != null)
                    {
                        items.Add(new(title, "Đã đến điểm", ShortTime(s.ArrivedAt), MilestoneState.Active));
                    }
                    else if (p.Status == "Failed")
                    {
                        items.Add(new(title, "Đã dừng do sự cố", null, MilestoneState.Failed));
                    }
                    else if (p.Status == "InProgress" && i == firstUnfinishedIdx)
                    {
                        items.Add(new(title, "Đang tới điểm", null, MilestoneState.Active));
                    }
                    else
                    {
                        items.Add(new(title, "Chưa tới lượt", null, MilestoneState.Pending));
                    }
                    break;
            }
        }

        // 3. Bàn giao Kho (chỉ hiện khi có hồ sơ bàn giao hoặc cần bàn giao)
        if (p.Handover is {} h)
        {
            if (h.ConfirmedAt != null)
            {
                items.Add(new("Bàn giao Kho", "Kho đã xác nhận", ShortTime(h.ConfirmedAt), MilestoneState.Done));
            }
            else if (h.HandedOverAt != null)
            {
                items.Add(new("Bàn giao Kho", "Đã bàn giao Kho", ShortTime(h.HandedOverAt), MilestoneState.Done));
            }
            else if (h.ArrivedAt != null)
            {
                items.Add(new("Bàn giao Kho", "Đã đến nơi bàn giao", ShortTime(h.ArrivedAt), MilestoneState.Active));
            }
            else
            {
                items.Add(new("Bàn giao Kho", "Chờ bàn giao Kho", null, MilestoneState.Active));
            }
        }
        else if (p.CanHandover)
        {
            items.Add(new("Bàn giao Kho", "Cần bàn giao Kho", null, MilestoneState.Active));
        }

        // 4. Về Kho / Hoàn tất
        if (p.Status == "Failed")
        {
            var subtitle = p.DepotReturn?.ReturnedAt != null
                ? $"Đã về Kho · {ShortTime(p.DepotReturn.ReturnedAt)}"
                : p.DepotReturn?.StartedAt != null
                    ? "Đang về Kho"
                    : "Kết thúc do sự cố";
            items.Add(new("Giao thất bại", subtitle, ShortTime(p.WorkCompletedAt), MilestoneState.Failed));
        }
        else if (p.DepotReturn is {} dr)
        {
            if (dr.ReturnedAt != null)
            {
                items.Add(new("Về Kho", "Đã xác nhận về Kho", ShortTime(dr.ReturnedAt), MilestoneState.Done));
            }
            else if (dr.StartedAt != null)
            {
                var eta = dr.EstimatedAt != null ? $" · Dự kiến {ShortTime(dr.EstimatedAt)}" : "";
                items.Add(new("Về Kho", "Đang về Kho" + eta, ShortTime(dr.StartedAt), MilestoneState.Active));
            }
            else if (p.WorkCompletedAt != null)
            {
                items.Add(new("Về Kho", "Hoàn tất giao, chưa về Kho", ShortTime(p.WorkCompletedAt), MilestoneState.Active));
            }
            else
            {
                items.Add(new("Về Kho", "Chưa tới lượt", null, MilestoneState.Pending));
            }
        }
        else if (p.WorkCompletedAt != null)
        {
            items.Add(new("Hoàn tất", "Đã hoàn tất công việc", ShortTime(p.WorkCompletedAt), MilestoneState.Done));
        }
        else
        {
            items.Add(new("Về Kho / Hoàn tất", "Chưa tới lượt", null, MilestoneState.Pending));
        }

        return items;
    }

    private static UIElement BuildTimelineCard(ExecutionProgress p)
    {
        var milestones = BuildMilestones(p);
        var container = new StackPanel();
        container.Children.Add(new TextBlock
        {
            Text = "Tiến trình hành trình",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("#172033"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        for (var i = 0; i < milestones.Count; i++)
        {
            var m = milestones[i];
            var isFirst = i == 0;
            var isLast = i == milestones.Count - 1;

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var rail = new Grid();
            if (!isFirst)
            {
                var prevDone = milestones[i - 1].State == MilestoneState.Done;
                rail.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 2,
                    Height = 10,
                    Fill = BrushOf(prevDone ? "#16A34A" : "#DCE5F0"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 0, 0, 0)
                });
            }
            if (!isLast)
            {
                rail.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 2,
                    Fill = BrushOf(m.State == MilestoneState.Done ? "#16A34A" : "#DCE5F0"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = new Thickness(0, 26, 0, 0)
                });
            }

            var (glyph, bg, border, fg, thickness) = m.State switch
            {
                MilestoneState.Done => ("✓", "#16A34A", "#16A34A", "#FFFFFF", 1.5),
                MilestoneState.Active => ("→", "#2563EB", "#DBEAFE", "#FFFFFF", 3.0),
                MilestoneState.Failed => ("!", "#DC2626", "#FEE2E2", "#FFFFFF", 3.0),
                _ => ("○", "#FFFFFF", "#CBD5E1", "#94A3B8", 1.5)
            };

            var dot = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = BrushOf(bg),
                BorderBrush = BrushOf(border),
                BorderThickness = new Thickness(thickness),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
                Child = new TextBlock
                {
                    Text = glyph,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushOf(fg),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            rail.Children.Add(dot);
            row.Children.Add(rail);

            var content = new StackPanel
            {
                Margin = new Thickness(8, 2, 0, isLast ? 2 : 14)
            };
            var titleColor = m.State switch
            {
                MilestoneState.Active => "#1D4ED8",
                MilestoneState.Failed => "#991B1B",
                MilestoneState.Pending => "#64748B",
                _ => "#172033"
            };
            content.Children.Add(new TextBlock
            {
                Text = m.Title,
                FontSize = 13,
                FontWeight = m.State == MilestoneState.Pending ? FontWeights.Normal : FontWeights.SemiBold,
                Foreground = BrushOf(titleColor),
                TextWrapping = TextWrapping.Wrap
            });

            var subText = string.IsNullOrWhiteSpace(m.TimeText)
                ? m.Subtitle
                : $"{m.Subtitle} · {m.TimeText}";
            var subColor = m.State switch
            {
                MilestoneState.Done => "#166534",
                MilestoneState.Active => "#2563EB",
                MilestoneState.Failed => "#B91C1C",
                _ => "#64748B"
            };
            content.Children.Add(new TextBlock
            {
                Text = subText,
                FontSize = 12,
                Foreground = BrushOf(subColor),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });

            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            container.Children.Add(row);
        }

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = BrushOf("#DCE5F0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = container
        };
    }

    private void RenderDetail(SimulationDetail d)
    {
        detail.Children.Clear();

        // 1. Header card gọn
        var headerStack = new StackPanel();
        headerStack.Children.Add(new TextBlock
        {
            Text = $"{d.Driver.Name} · {d.Driver.DriverCode}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("#172033"),
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(d.Driver.VehicleType))
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = d.Driver.VehicleType,
                FontSize = 12,
                Foreground = BrushOf("#475569"),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        if (d.Progress is {} prog)
        {
            var badgeInfo = TripStatusBadge(prog.Status);
            var tripRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            tripRow.Children.Add(new TextBlock
            {
                Text = d.Driver.TripCode ?? prog.TripCode,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("#152238"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            tripRow.Children.Add(MakeBadge(badgeInfo.Label, badgeInfo.Bg, badgeInfo.Border, badgeInfo.Fg, 12));
            headerStack.Children.Add(tripRow);
        }
        else if (!string.IsNullOrWhiteSpace(d.Driver.TripCode))
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = d.Driver.TripCode,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("#152238"),
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        detailGps = new TextBlock
        {
            Text = GpsDescription(state.Selected ?? d.Driver),
            FontSize = 12,
            Foreground = BrushOf("#475569"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        headerStack.Children.Add(detailGps);

        detail.Children.Add(new Border
        {
            Background = Brushes.White,
            BorderBrush = BrushOf("#DCE5F0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = headerStack
        });

        if (d.RouteIssue != null)
        {
            detail.Children.Add(new Border
            {
                Background = BrushOf("#FEF3C7"),
                BorderBrush = BrushOf("#FCD34D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Child = new TextBlock
                {
                    Text = d.RouteIssue,
                    FontSize = 12,
                    Foreground = BrushOf("#92400E"),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        if (d.Progress is not {} p)
        {
            return;
        }

        // 2. Timeline hành trình
        detail.Children.Add(BuildTimelineCard(p));

        // 3. Ảnh bằng chứng (chỉ hiện khi có ảnh, thu gọn mặc định)
        var allEvidence = p.Stops
            .SelectMany(s => s.Evidence)
            .Concat(p.Handover?.Evidence ?? [])
            .ToArray();
        if (allEvidence.Length > 0)
        {
            var evidencePanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            Evidence(d.Driver, p.TripId, allEvidence, evidencePanel);
            detail.Children.Add(new Border
            {
                Background = Brushes.White,
                BorderBrush = BrushOf("#DCE5F0"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Child = new Expander
                {
                    Header = $"Ảnh bằng chứng ({allEvidence.Length})",
                    IsExpanded = false,
                    Content = evidencePanel
                }
            });
        }

        // 4. Nút Mở chi tiết chuyến full-width
        var openTripBtn = new Button
        {
            Content = "Mở chi tiết chuyến",
            MinHeight = 38,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 4)
        };
        openTripBtn.SetResourceReference(StyleProperty, "WorkspacePrimaryButton");
        openTripBtn.Click += (_, _) => OpenTripRequested?.Invoke(p.TripId);
        detail.Children.Add(openTripBtn);
    }

    private static string StopStatus(ExecutionStop s)=>s.Status switch{"Completed"=>"Đã ghi đủ","Partial"=>"Đã ghi một phần","Failed"=>"Thất bại",_=>s.ServiceStartedAt!=null?"Đang xử lý":s.ArrivedAt!=null?"Đã đến":"Chưa đến"};
    private string GpsDescription(SimulationDriver row)
    {
        var gpsLabel = row.Position is null
            ? "Chưa có vị trí"
            : state.IsStale(row)
                ? "Vị trí cũ"
                : "Vị trí mới";
        var accuracy = row.Position?.AccuracyMeters?.ToString("0.#") ?? "—";
        return $"GPS mô phỏng · {gpsLabel} · Chính xác {accuracy} m\nCập nhật: {Time(row.Position?.RecordedAt)}";
    }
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
    private void Evidence(SimulationDriver row, long trip, IReadOnlyList<ExecutionFile> files, Panel? target = null)
    {
        var host = target ?? detail;
        foreach (var file in files)
        {
            var btn = Button("Xem / tải · " + file.Name, async () => await LoadEvidenceAsync(row, trip, file.Id, bytes =>
            {
                BitmapImage bitmap;
                try
                {
                    using var stream = new MemoryStream(bytes);
                    bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    MessageBox.Show(
                        Window.GetWindow(this),
                        "Không đọc được nội dung ảnh bằng chứng. Tệp có thể bị lỗi hoặc không đúng định dạng ảnh.",
                        "Không thể xem ảnh",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                var body = new DockPanel();
                var save = Button("Lưu ảnh", () =>
                {
                    var dialog = new Microsoft.Win32.SaveFileDialog
                    {
                        FileName = Path.GetFileName(file.Name),
                        Filter = "Image|*.png;*.jpg;*.jpeg"
                    };
                    if (dialog.ShowDialog() == true)
                    {
                        try
                        {
                            File.WriteAllBytes(dialog.FileName, bytes);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                        {
                            MessageBox.Show(
                                Window.GetWindow(this),
                                "Không lưu được tệp ảnh xuống vị trí đã chọn. Hãy kiểm tra quyền ghi hoặc dung lượng ổ đĩa.",
                                "Không thể lưu ảnh",
                                MessageBoxButton.OK,
                                MessageBoxImage.Warning);
                        }
                    }
                });
                DockPanel.SetDock(save, Dock.Top);
                body.Children.Add(save);
                body.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform });
                new Window
                {
                    Owner = Window.GetWindow(this),
                    Title = file.Name,
                    Width = 800,
                    Height = 650,
                    Content = body
                }.Show();
            }));
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            host.Children.Add(btn);
        }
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
