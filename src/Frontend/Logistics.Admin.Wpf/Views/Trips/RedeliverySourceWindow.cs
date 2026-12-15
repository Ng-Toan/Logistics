using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class RedeliverySourceWindow : RedeliveryWindow
{
    private readonly ITripApiClient api;
    private WarehouseSource source;
    private readonly Func<Task> changed;
    private readonly Action<RedeliverySaved> openSaved;
    private readonly TextBlock subtitle;
    private Grid? summaryGrid;
    private Border? goodsCard;
    private Border? numbersCard;
    public RedeliverySourceWindow(ITripApiClient api,WarehouseSource source,Func<Task> changed,Action<RedeliverySaved> openSaved):base("Chi tiết nguồn giao bổ sung")
    {
        this.api=api;this.source=source;this.changed=changed;this.openSaved=openSaved;
        var width=Math.Max(500,Math.Min(1180,SystemParameters.WorkArea.Width-32));
        var height=Math.Max(350,Math.Min(820,SystemParameters.WorkArea.Height-32));
        MinWidth=Math.Min(640,width);MinHeight=Math.Min(420,height);Width=width;Height=height;
        subtitle=ConfigureDetailLayout($"{source.CargoName} · {source.CargoCode}");
        Action("Tạo yêu cầu giao bổ sung",()=>{new RedeliveryCreateWindow(api,[this.source],async saved=>{new RedeliveryRecordWindow(api,saved,changed,true){Owner=this}.Show();await Refresh();}){Owner=this}.Show();return Task.CompletedTask;},primary:true,enabled:()=>RedeliveryPresentation.StateKey(this.source)==3,icon:"Add24");
        Action("Tải lại nguồn",Refresh,icon:"ArrowClockwise24");CloseAction(); Render();
        SizeChanged+=(_,e)=>{if(e.WidthChanged)ReflowSummary();};
    }
    private async Task Refresh()
    {
        var rows=await api.WarehouseSourcesAsync(Token);if(ClosedAlready)return;
        var current=rows.SingleOrDefault(s=>s.ItemId==source.ItemId&&s.SourceKind==source.SourceKind);
        if(current==null){source=source with{Status="Unavailable"};UpdateActions();Feedback.Text="Nguồn không còn trong danh sách. Đóng và tải lại danh sách.";Body.IsEnabled=false;return;}
        source=current;Render();UpdateActions();await changed();
    }
    private void Render()
    {
        Body.Children.Clear();
        subtitle.Text=$"{source.CargoName} · {source.CargoCode}";
        summaryGrid=new Grid{Name="SourceSummaryGrid",Margin=new(0,0,0,16)};
        summaryGrid.ColumnDefinitions.Add(new(){Width=new(1.1,GridUnitType.Star)});summaryGrid.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        summaryGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});summaryGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var goods=Section("Hàng và nơi giao",out var goodsBorder);goodsCard=goodsBorder;
        var goodsRows=Rows(150);goods.Children.Add(goodsRows);
        ValueRow(goodsRows,"Khách hàng",source.Customer);ValueRow(goodsRows,"Đơn vị",source.Unit);
        ValueRow(goodsRows,"Lấy tại",source.SourceKind=="Uncollected"?source.PickupAddress??"Nguồn gốc":"Kho công ty");ValueRow(goodsRows,"Giao đến",source.DeliveryAddress);
        goods.Children.Add(Divider());goods.Children.Add(RedeliveryUi.Text("Hồ sơ liên quan",17,true));
        var tools=new WrapPanel{Margin=new(0,4,0,0)};goods.Children.Add(tools);
        tools.Children.Add(WhiteButton(source.TripCode,()=>TripDetailWindow.OpenOrActivate(api,source.TripId,true,this)));
        tools.Children.Add(WhiteButton(source.RequestCode,()=>Requests.TransportRequestDetailWindow.OpenOrActivate(source.RequestId,this)));
        if(source.RootRequestId is {} id && id!=source.RequestId)tools.Children.Add(WhiteButton(source.RootRequestCode??"Hồ sơ gốc",()=>Requests.TransportRequestDetailWindow.OpenOrActivate(id,this)));
        goods.Children.Add(Hint($"Yêu cầu gốc: {source.RootRequestCode??"Chưa có thông tin"}   |   Hợp đồng: {source.RootContractCode??"Chưa có thông tin"}"));

        var numbers=Section("Số liệu nguồn",out var numbersBorder);numbersCard=numbersBorder;
        var numberRows=Rows(215);numbers.Children.Add(numberRows);
        string Amount(decimal? value,string unit)=>value is {} n?$"{RedeliveryPresentation.Number(n)} {unit}":"Chưa có thông tin";
        if(source.SourceKind=="Uncollected")
        {
            ValueRow(numberRows,"Hàng chưa lấy tại nguồn gốc",Amount(source.Quantity,source.Unit)+" / "+Amount(source.WeightKg,"kg"));
            ValueRow(numberRows,"Đã tổ chức bổ sung",Amount(source.ReservedQuantity,source.Unit)+" / "+Amount(source.ReservedWeightKg,"kg"));
            numbers.Children.Add(Divider());
            var available=Rows(215);numbers.Children.Add(available);
            ValueRow(available,"Còn có thể lập",Amount(source.AvailableQuantity,source.Unit)+" / "+Amount(source.AvailableWeightKg,"kg"),true);
        }
        else
        {
            ValueRow(numberRows,"Hàng đã bàn giao",Amount(source.Quantity,source.Unit));
            ValueRow(numberRows,"Kho xác nhận",Amount(source.ConfirmedQuantity,source.Unit));
            ValueRow(numberRows,"Khối lượng nguồn",Amount(source.WeightKg,"kg"));
            ValueRow(numberRows,"Đã đưa vào hồ sơ",Amount(source.ReservedQuantity,source.Unit)+" / "+Amount(source.ReservedWeightKg,"kg"));
            numbers.Children.Add(Divider());
            var available=Rows(215);numbers.Children.Add(available);
            ValueRow(available,"Còn có thể lập yêu cầu",source.Status=="Confirmed"?Amount(source.AvailableQuantity,source.Unit)+" / "+Amount(source.AvailableWeightKg,"kg"):"Chờ xác nhận Kho",true);
        }
        if(RedeliveryPresentation.StateKey(source)==4)numbers.Children.Add(Hint("Nguồn đã được đưa hết vào hồ sơ bổ sung."));
        if(source.Status=="Confirmed"&&source.WeightKg==null)
        {
            numbers.Children.Add(Hint("Hồ sơ bàn giao cũ chưa lưu khối lượng. Cần bổ sung kg có căn cứ trước khi tạo yêu cầu giao bổ sung."));
            numbers.Children.Add(WhiteButton("Bổ sung khối lượng nguồn",()=>new RedeliveryMeasurementWindow(api,source,Refresh){Owner=this}.Show(),"Add24"));
        }
        summaryGrid.Children.Add(goodsCard);summaryGrid.Children.Add(numbersCard);Body.Children.Add(summaryGrid);ReflowSummary();

        var history=Section("Lịch sử giao bổ sung",out var historyCard);Body.Children.Add(historyCard);
        if(source.Children.Count==0)history.Children.Add(RedeliveryUi.Text("Chưa có hồ sơ giao bổ sung từ nguồn này."));
        else history.Children.Add(HistoryTable());
        Feedback.Text=RedeliveryPresentation.SelectionReason([source])??"Nguồn đủ điều kiện lập yêu cầu giao bổ sung.";
        if(RedeliveryPresentation.StateKey(source)==4)
        {
            var active=source.Children.Where(c=>c.Status!="Cancelled").Select(c=>c.RequestCode).Distinct().ToArray();
            history.Children.Add(Hint($"Toàn bộ {RedeliveryPresentation.Number(source.Quantity)} {source.Unit} đã được đưa vào hồ sơ bổ sung{(active.Length>0?": "+string.Join(", ",active):"")}. Đây chưa phải xác nhận đã giao xong."));
            Feedback.Text="Không còn lượng để tạo yêu cầu mới.";
        }
    }

    private void ReflowSummary()
    {
        if(summaryGrid is null||goodsCard is null||numbersCard is null)return;
        var narrow=(ActualWidth>0?ActualWidth:Width)<980;
        Grid.SetColumnSpan(goodsCard,narrow?2:1);Grid.SetColumn(numbersCard,narrow?0:1);Grid.SetRow(numbersCard,narrow?1:0);Grid.SetColumnSpan(numbersCard,narrow?2:1);
        goodsCard.Margin=narrow?new(0,0,0,14):new(0,0,8,0);numbersCard.Margin=narrow?new(0):new(8,0,0,0);
    }

    private static StackPanel Section(string title,out Border border)
    {
        var panel=new StackPanel();var heading=RedeliveryUi.Text(title,17,true);heading.Margin=new(0,0,0,10);panel.Children.Add(heading);
        border=RedeliveryUi.Card(panel);border.CornerRadius=new(4);border.Padding=new(16);border.Margin=new(0);return panel;
    }
    private static Grid Rows(double labelWidth)
    {
        var rows=new Grid();rows.ColumnDefinitions.Add(new(){Width=new(labelWidth)});rows.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});return rows;
    }
    private static void ValueRow(Grid grid,string label,string value,bool strong=false)
    {
        var index=grid.RowDefinitions.Count;grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var caption=RedeliveryUi.Text(label,14);caption.Margin=new(0,4,12,7);
        var content=RedeliveryUi.Text(value,14,strong);content.Margin=new(0,4,0,7);Grid.SetRow(caption,index);Grid.SetRow(content,index);Grid.SetColumn(content,1);
        grid.Children.Add(caption);grid.Children.Add(content);
    }
    private static Border Divider()=>new(){Height=1,Background=new SolidColorBrush(Color.FromRgb(220,228,239)),Margin=new(0,12,0,10)};
    private static TextBlock Hint(string text)
    {
        var hint=RedeliveryUi.Text(text);hint.Foreground=new SolidColorBrush(Color.FromRgb(100,116,139));hint.Margin=new(0,10,0,0);return hint;
    }
    private Button WhiteButton(string label,Action action,string icon="Open24")
    {
        var button=RedeliveryUi.Button(label,action,icon:icon);button.SetResourceReference(StyleProperty,"WorkspaceToolbarButton");return button;
    }
    private Border HistoryTable()
    {
        var table=new Grid{Name="RedeliveryHistoryGrid",MinWidth=850};
        foreach(var width in new[]{new GridLength(1.2,GridUnitType.Star),new GridLength(1.2,GridUnitType.Star),new GridLength(100),new GridLength(110),new GridLength(1.5,GridUnitType.Star),GridLength.Auto})table.ColumnDefinitions.Add(new(){Width=width});
        void Cell(UIElement content,int row,int column,bool header=false)
        {
            var cell=new Border{Child=content,Padding=new(10,8,10,8),BorderBrush=new SolidColorBrush(Color.FromRgb(233,239,246)),BorderThickness=new(0,0,0,1),Background=header?new SolidColorBrush(Color.FromRgb(238,243,249)):Brushes.White};
            Grid.SetRow(cell,row);Grid.SetColumn(cell,column);table.Children.Add(cell);
        }
        TextBlock Text(string text,bool header=false)
        {var block=RedeliveryUi.Text(text,13,header);block.Margin=new(0);block.VerticalAlignment=VerticalAlignment.Center;return block;}
        table.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var headers=new[]{"Mã yêu cầu","Trạng thái","Số lượng","Khối lượng","Chuyến","Thao tác"};
        for(var i=0;i<headers.Length;i++)Cell(Text(headers[i],true),0,i,true);
        foreach(var child in source.Children)
        {
            var row=table.RowDefinitions.Count;table.RowDefinitions.Add(new(){Height=GridLength.Auto});
            Cell(Text(child.RequestCode),row,0);Cell(Text(RedeliveryPresentation.RequestStatus(child.Status)),row,1);
            Cell(Text($"{RedeliveryPresentation.Number(child.Quantity)} {source.Unit}"),row,2);Cell(Text($"{RedeliveryPresentation.Number(child.WeightKg)} kg"),row,3);
            Cell(Text(child.TripId.HasValue?$"{child.TripCode??"Đã tạo chuyến"} · {Logistics.Admin.Wpf.ViewModels.TripPresentation.Status(child.TripStatus??"")}":"Chưa tạo chuyến"),row,4);
            var actions=new StackPanel{Orientation=Orientation.Horizontal};
            var open=WhiteButton("Mở hồ sơ",()=>openSaved(new(child.RequestId,child.RequestCode,child.Status,0)));open.DataContext=child;open.ToolTip=$"Mở {child.RequestCode}";open.Margin=new(0);actions.Children.Add(open);
            if(child.TripId is {} tripId)
            {
                var trip=WhiteButton("Mở chuyến",()=>TripDetailWindow.OpenOrActivate(api,tripId,true,this));trip.ToolTip=$"Mở {child.TripCode}";trip.Margin=new(8,0,0,0);actions.Children.Add(trip);
            }
            Cell(actions,row,5);
        }
        return new Border{CornerRadius=new(4),BorderBrush=new SolidColorBrush(Color.FromRgb(220,228,239)),BorderThickness=new(1),Child=new ScrollViewer{Content=table,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled}};
    }
}

public sealed class RedeliveryMeasurementWindow : RedeliveryWindow
{
    public RedeliveryMeasurementWindow(ITripApiClient api,WarehouseSource source,Func<Task> changed):base("Bổ sung khối lượng nguồn",660,540)
    {
        Body.Children.Add(RedeliveryUi.Text($"{source.CargoCode} · {source.CargoName}\nToàn bộ nguồn tại Kho: {RedeliveryPresentation.Number(source.Quantity)} {source.Unit}",16,true));
        var kg=new RedeliveryField(Body,"Tổng khối lượng của phần hàng đang có tại Kho (kg)");
        var basis=new RedeliveryField(Body,"Căn cứ xác minh",hint:"Nhập căn cứ cân/xác minh toàn bộ nguồn, không phải kg của một bao hoặc phần chọn giao.");
        Action("Lưu",async()=>
        {
            var valid=kg.Decimal(out var weight);valid=basis.Require("Nhập căn cứ xác minh.")&&valid;if(!valid)return;
            await api.MeasureSourceAsync(source.ItemId,new(source.RowVersion,Guid.NewGuid(),weight,basis.Input.Text.Trim()),Token);
            if(ClosedAlready)return;await changed();if(!ClosedAlready)Close();
        },true,true,icon:"Save24");CloseAction("Hủy");
    }
}

