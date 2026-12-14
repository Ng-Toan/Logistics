using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class RedeliverySourceWindow : RedeliveryWindow
{
    private readonly ITripApiClient api;
    private WarehouseSource source;
    private readonly Func<Task> changed;
    private readonly Action<RedeliverySaved> openSaved;
    public RedeliverySourceWindow(ITripApiClient api,WarehouseSource source,Func<Task> changed,Action<RedeliverySaved> openSaved):base("Chi tiết nguồn giao bổ sung")
    {
        this.api=api;this.source=source;this.changed=changed;this.openSaved=openSaved;
        Action("Tạo yêu cầu giao bổ sung",()=>{new RedeliveryCreateWindow(api,[this.source],async saved=>{new RedeliveryRecordWindow(api,saved,changed,true){Owner=this}.Show();await Refresh();}){Owner=this}.Show();return Task.CompletedTask;},primary:true,enabled:()=>RedeliveryPresentation.StateKey(this.source)==3,icon:"Add24");
        Action("Tải lại nguồn",Refresh,icon:"ArrowClockwise24");CloseAction(); Render();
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
        var goods=RedeliveryUi.Section(Body,"Hàng và nơi giao");
        goods.Children.Add(RedeliveryUi.Text($"{source.CargoName} · {source.CargoCode}",16,true));
        goods.Children.Add(RedeliveryUi.Text($"Khách hàng: {source.Customer}\nĐơn vị: {source.Unit}\nLấy tại: {(source.SourceKind=="Uncollected"?source.PickupAddress:"Kho công ty")}\nGiao đến: {source.DeliveryAddress}"));
        var numbers=RedeliveryUi.Section(Body,"Số liệu nguồn");
        string Amount(decimal? value,string unit)=>value is {} n?$"{RedeliveryPresentation.Number(n)} {unit}":"Chưa có thông tin";
        numbers.Children.Add(RedeliveryUi.Text(source.SourceKind=="Uncollected"?$"Hàng chưa lấy tại nguồn gốc: {Amount(source.Quantity,source.Unit)} / {Amount(source.WeightKg,"kg")}\nĐã tổ chức bổ sung: {Amount(source.ReservedQuantity,source.Unit)} / {Amount(source.ReservedWeightKg,"kg")}\nCòn có thể lập: {Amount(source.AvailableQuantity,source.Unit)} / {Amount(source.AvailableWeightKg,"kg")}":$"Hàng đã bàn giao: {Amount(source.Quantity,source.Unit)}\nKho xác nhận: {Amount(source.ConfirmedQuantity,source.Unit)}\nKhối lượng nguồn có căn cứ: {Amount(source.WeightKg,"kg")}\nĐã đưa vào hồ sơ bổ sung: {Amount(source.ReservedQuantity,source.Unit)} / {Amount(source.ReservedWeightKg,"kg")}\nCòn có thể lập yêu cầu: {(source.Status=="Confirmed"?Amount(source.AvailableQuantity,source.Unit)+" / "+Amount(source.AvailableWeightKg,"kg"):"Chờ xác nhận Kho")}"));
        if(source.Status=="Confirmed"&&source.WeightKg==null)
        {
            var legacy=RedeliveryUi.Section(Body,"Cần bổ sung khối lượng nguồn");
            legacy.Children.Add(RedeliveryUi.Text("Hồ sơ bàn giao cũ chưa lưu khối lượng. Cần bổ sung kg có căn cứ trước khi tạo yêu cầu giao bổ sung."));
            legacy.Children.Add(RedeliveryUi.Button("Bổ sung khối lượng nguồn",()=>new RedeliveryMeasurementWindow(api,source,Refresh){Owner=this}.Show(),icon:"Add24"));
        }
        var links=RedeliveryUi.Section(Body,"Hồ sơ liên quan");var tools=new WrapPanel();links.Children.Add(tools);
        tools.Children.Add(RedeliveryUi.Button(source.TripCode,()=>new TripDetailWindow(api,source.TripId,true){Owner=this}.Show()));
        tools.Children.Add(RedeliveryUi.Button(source.RequestCode,()=>new Requests.TransportRequestDetailWindow(source.RequestId){Owner=this}.Show()));
        if(source.RootRequestId is {} id && id!=source.RequestId)tools.Children.Add(RedeliveryUi.Button(source.RootRequestCode??"Hồ sơ gốc",()=>new Requests.TransportRequestDetailWindow(id){Owner=this}.Show()));
        links.Children.Add(RedeliveryUi.Text($"Hồ sơ gốc: {source.RootRequestCode??"Chưa có thông tin"} · Hợp đồng: {source.RootContractCode??"Chưa có thông tin"}",12));
        var history=RedeliveryUi.Section(Body,"Lịch sử giao bổ sung");
        if(source.Children.Count==0)history.Children.Add(RedeliveryUi.Text("Chưa có hồ sơ giao bổ sung từ nguồn này."));
        foreach(var child in source.Children)
        {
            var row=new StackPanel();
            row.Children.Add(RedeliveryUi.Text($"{child.RequestCode} · {RedeliveryPresentation.RequestStatus(child.Status)}",14,true));
            row.Children.Add(RedeliveryUi.Text($"{RedeliveryPresentation.Number(child.Quantity)} {source.Unit} / {RedeliveryPresentation.Number(child.WeightKg)} kg\n{(child.TripId.HasValue?child.TripCode+" · "+Logistics.Admin.Wpf.ViewModels.TripPresentation.Status(child.TripStatus??""):"Chưa tạo chuyến")}"));
            var actions=new WrapPanel();row.Children.Add(actions);
            actions.Children.Add(RedeliveryUi.Button("Mở "+child.RequestCode,()=>openSaved(new(child.RequestId,child.RequestCode,child.Status,0))));
            if(child.TripId is {} tripId)actions.Children.Add(RedeliveryUi.Button("Mở "+child.TripCode,()=>new TripDetailWindow(api,tripId,true){Owner=this}.Show()));
            history.Children.Add(RedeliveryUi.Card(row));
        }
        Feedback.Text=RedeliveryPresentation.SelectionReason([source])??"Nguồn đủ điều kiện lập yêu cầu giao bổ sung.";
        if(RedeliveryPresentation.StateKey(source)==4)
        {
            var active=source.Children.Where(c=>c.Status!="Cancelled").Select(c=>c.RequestCode).Distinct().ToArray();
            Feedback.Text=$"Không còn lượng để tạo yêu cầu mới. Toàn bộ {RedeliveryPresentation.Number(source.Quantity)} {source.Unit} đã được đưa vào hồ sơ bổ sung{(active.Length>0?": "+string.Join(", ",active):"")}. Xem lịch sử để mở từng hồ sơ; đây chưa phải xác nhận đã giao xong.";
        }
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

