using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class RedeliveryView : UserControl
{
    private readonly ITripApiClient api;
    private CancellationTokenSource? lifetime;
    private int revision;
    private readonly DataGrid grid = new() { Name="SourceGrid", AutoGenerateColumns=false, CanUserAddRows=false, IsReadOnly=true, SelectionMode=DataGridSelectionMode.Extended, SelectionUnit=DataGridSelectionUnit.FullRow, BorderThickness=new(0) };
    private readonly FluentSearchBox search = new()
    {
        Name = "SourceSearch", MinWidth = 240, MinHeight = 36,
        PlaceholderText = "Tìm khách hàng, chuyến, yêu cầu hoặc lô hàng", ClearButtonEnabled = true
    };
    private readonly ComboBox filter = new()
    {
        Name = "SourceStateFilter", MinWidth = 200,
        ItemsSource = new[] { "Tất cả nguồn", "Chờ xác nhận Kho", "Thiếu thông tin kg", "Có thể lập yêu cầu", "Đã đưa hết vào hồ sơ", "Cần kiểm tra dữ liệu" },
        SelectedIndex = 0
    };
    private readonly TextBlock feedback = RedeliveryUi.Text("");
    private readonly TextBlock selection = RedeliveryUi.Text("");
    private readonly TextBlock empty = RedeliveryUi.Text("");
    private readonly TextBlock count = RedeliveryUi.Text("");
    private readonly Button create, detail, reload;
    private IReadOnlyList<WarehouseSource> rows = [];
    private readonly RedeliveryRecordsPanel records;

    public RedeliveryView(ITripApiClient api)
    {
        this.api=api;
        Resources.MergedDictionaries.Add(new global::Wpf.Ui.Markup.ThemesDictionary { Theme = global::Wpf.Ui.Appearance.ApplicationTheme.Light });
        Resources.MergedDictionaries.Add(new global::Wpf.Ui.Markup.ControlsDictionary());
        RedeliveryUi.Resources(Resources);
        Background=RedeliveryUi.Background;
        search.SetResourceReference(StyleProperty, typeof(global::Wpf.Ui.Controls.TextBox));
        var page = new DockPanel { Margin = new Thickness(26, 18, 26, 18) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(heading, Dock.Top);
        heading.Children.Add(RedeliveryUi.Text("Quản lý giao bổ sung", 26, true));
        heading.Children.Add(RedeliveryUi.Text("Tổ chức giao bổ sung từ kho hoặc hàng chưa lấy tại nguồn gốc."));
        page.Children.Add(heading);
        var root = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        foreach(var height in new[]{GridLength.Auto,GridLength.Auto,GridLength.Auto,new GridLength(1,GridUnitType.Star)}) root.RowDefinitions.Add(new(){Height=height});
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        root.Children.Add(tools);
        create=RedeliveryUi.Button("Tạo yêu cầu giao bổ sung",()=>OpenCreate(Selected()),true,"Add24");
        detail=RedeliveryUi.Button("Xem chi tiết",OpenDetail,false,"Eye24");
        reload=RedeliveryUi.Button("Làm mới",async()=>await ReloadAsync(),false,"ArrowClockwise24");
        tools.Children.Add(create); tools.Children.Add(detail); tools.Children.Add(reload);
        var filters=new Grid(); filters.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)}); filters.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var find=new StackPanel { Margin=new(0,0,16,0) }; find.Children.Add(RedeliveryUi.Text("Tìm khách hàng, mã chuyến, mã yêu cầu hoặc lô hàng",12)); find.Children.Add(search); filters.Children.Add(find);
        var status=new StackPanel(); status.Children.Add(RedeliveryUi.Text("Tình trạng nguồn",12)); status.Children.Add(filter); Grid.SetColumn(status,1); filters.Children.Add(status);
        var card=RedeliveryUi.Card(filters); Grid.SetRow(card,1); root.Children.Add(card);
        var info=new StackPanel { Margin=new(0,8,0,8) }; info.Children.Add(count); info.Children.Add(selection); info.Children.Add(RedeliveryUi.Text("Giữ Ctrl hoặc Shift để chọn nhiều nguồn cùng yêu cầu cha. Nhấp đúp để xem một nguồn.",12)); info.Children.Add(feedback); Grid.SetRow(info,2); root.Children.Add(info);
        grid.SetResourceReference(StyleProperty,"WorkspaceDataGrid"); filter.SetResourceReference(StyleProperty,"WorkspaceChoiceFilter");
        Column("Khách hàng",nameof(RedeliverySourceRow.Customer),1.15);
        Column("Lô hàng",nameof(RedeliverySourceRow.Cargo),1.2);
        Column("Chuyến nguồn",nameof(RedeliverySourceRow.TripCode),1);
        Column("Có thể giao bổ sung",nameof(RedeliverySourceRow.Available),1.15,true);
        Column("Đã vào hồ sơ",nameof(RedeliverySourceRow.Reserved),.9,true);
        Column("Điểm giao",nameof(RedeliverySourceRow.Address),1.15);
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Tình trạng nguồn", Width = new(1.2, DataGridLengthUnitType.Star),
            Binding = new Binding(nameof(RedeliverySourceRow.State)),
            ElementStyle = SourceStatusStyle()
        });
        var table=new Grid(); table.Children.Add(grid); empty.HorizontalAlignment=HorizontalAlignment.Center; empty.VerticalAlignment=VerticalAlignment.Center; empty.Margin=new(24); table.Children.Add(empty);
        var tableCard=RedeliveryUi.Card(table); tableCard.Padding=new(0); Grid.SetRow(tableCard,3); root.Children.Add(tableCard);
        grid.SelectionChanged+=(_,_)=>UpdateSelection();
        grid.MouseDoubleClick+=(_,e)=>{if(e.OriginalSource is DependencyObject d && FindRow(d)!=null)OpenDetail();};
        search.TextChanged+=(_,_)=>Filter(); filter.SelectionChanged+=(_,_)=>Filter();
        Loaded+=async(_,_)=>{if(lifetime!=null)return; lifetime=new(); await ReloadAsync();};
        Unloaded+=(_,_)=>{revision++;var stopped=lifetime;lifetime=null;if(stopped!=null)try{stopped.Cancel();}finally{stopped.Dispose();}};
        UpdateSelection();
        var tabs = new TabControl();
        tabs.SetResourceReference(StyleProperty, "WorkspaceTabControl");
        tabs.Items.Add(new TabItem { Header = "Nguồn hàng", Content = root });
        records=new RedeliveryRecordsPanel(api,(saved,context)=>new RedeliveryRecordWindow(api,saved,RecordsChanged,context:context){Owner=Window.GetWindow(this)}.Show());
        tabs.Items.Add(new TabItem { Header = "Hồ sơ giao bổ sung", Content = records });
        page.Children.Add(tabs);
        Content = page;
    }

    private Style SourceStatusStyle()
    {
        var style = new Style(typeof(TextBlock), (Style)FindResource("WorkspaceStatusPill"));
        style.Setters.Add(new Setter(TextBlock.ForegroundProperty, FindResource("StatusWarningText")));
        style.Setters.Add(new Setter(TextBlock.BackgroundProperty, FindResource("StatusWarningFill")));
        foreach (var (key, category) in new[] { (0, "Danger"), (3, "Positive"), (4, "Info") })
        {
            var trigger = new DataTrigger { Binding = new Binding(nameof(RedeliverySourceRow.StateKey)), Value = key };
            trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, FindResource($"Status{category}Text")));
            trigger.Setters.Add(new Setter(TextBlock.BackgroundProperty, FindResource($"Status{category}Fill")));
            style.Triggers.Add(trigger);
        }
        return style;
    }
    private static DataGridRow? FindRow(DependencyObject? d) { while(d!=null && d is not DataGridRow)d=VisualTreeHelper.GetParent(d); return d as DataGridRow; }
    private void Column(string title,string path,double width,bool numeric=false)
    {
        var style=new Style(typeof(TextBlock)); style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis)); style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center)); style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,new Binding(path)));
        if(numeric)style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
        grid.Columns.Add(new DataGridTextColumn { Header=title, Binding=new Binding(path), Width=new(width,DataGridLengthUnitType.Star), ElementStyle=style });
    }
    private WarehouseSource[] Selected()=>grid.SelectedItems.OfType<RedeliverySourceRow>().Select(r=>r.Source).ToArray();
    private void UpdateSelection()
    {
        var sources=Selected(); var reason=RedeliveryPresentation.SelectionReason(sources);
        create.IsEnabled=reason==null; detail.IsEnabled=sources.Length==1;
        selection.Text=reason??$"Đã chọn {sources.Length} nguồn. Có thể tạo yêu cầu giao bổ sung.";
    }
    public async Task ReloadAsync()
    {
        if(lifetime==null)return;
        var token=lifetime.Token; var version=++revision; reload.IsEnabled=false; feedback.Text="Đang tải nguồn hàng…";
        try
        {
            var loaded=await api.WarehouseSourcesAsync(token);
            if(token.IsCancellationRequested||version!=revision)return;
            rows=loaded; Filter(); feedback.Text="Đã cập nhật nguồn hàng.";
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception e) { if(version==revision) {feedback.Text=TripErrorMessage.From(e)+" Chọn Làm mới để thử tải lại."; if(rows.Count==0)empty.Text="Không tải được nguồn hàng.";} }
        finally { if(version==revision)reload.IsEnabled=true; }
    }
    private void Filter()
    {
        var ids=Selected().Select(s=>(s.SourceKind,s.ItemId)).ToHashSet();
        var text = search.Text.Trim();
        var selectedState = filter.SelectedIndex == 5 ? 0 : filter.SelectedIndex;
        var visible=rows.Where(s=>$"{s.TripCode} {s.RequestCode} {s.Customer} {s.CargoCode} {s.CargoName}".Contains(text,StringComparison.OrdinalIgnoreCase))
            .Where(s=>filter.SelectedIndex==0||RedeliveryPresentation.StateKey(s)==selectedState).Select(s=>new RedeliverySourceRow(s)).ToArray();
        grid.ItemsSource=visible;
        foreach(var row in visible.Where(r=>ids.Contains((r.Source.SourceKind,r.Source.ItemId))))grid.SelectedItems.Add(row);
        count.Text=$"{visible.Length} / {rows.Count} nguồn hàng";
        empty.Text=rows.Count==0?"Chưa có nguồn hàng tại Kho hoặc chưa lấy ở điểm gốc.":"Không có nguồn phù hợp. Thử đổi tìm kiếm hoặc bộ lọc.";
        empty.Visibility=visible.Length==0?Visibility.Visible:Visibility.Collapsed; UpdateSelection();
    }
    private void OpenDetail() { if(Selected() is [var source])new RedeliverySourceWindow(api,source,ReloadAsync,OpenSaved){Owner=Window.GetWindow(this)}.Show(); }
    private void OpenCreate(WarehouseSource[] sources) { if(RedeliveryPresentation.SelectionReason(sources)==null)new RedeliveryCreateWindow(api,sources,async saved=>{new RedeliveryRecordWindow(api,saved,ReloadAsync,true){Owner=Window.GetWindow(this)}.Show();await ReloadAsync();}){Owner=Window.GetWindow(this)}.Show(); }
    private void OpenSaved(RedeliverySaved saved)=>new RedeliveryRecordWindow(api,saved,ReloadAsync){Owner=Window.GetWindow(this)}.Show();
    private async Task RecordsChanged(){await ReloadAsync();await records.ReloadAsync();}
}

