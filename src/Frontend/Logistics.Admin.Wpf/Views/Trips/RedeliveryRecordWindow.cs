using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class RedeliveryRecordWindow : RedeliveryWindow
{
    private readonly ITripApiClient api;
    private readonly RedeliveryRecord? context;
    private readonly Func<Task> changed;
    private RedeliverySaved saved;
    private TripSummaryResponse? trip;
    private TripSummaryResponse? knownCreatedTrip;
    private bool tripCreationUnverified;
    internal Func<TripEditorWindow>? TripEditorFactory { get; set; }
    private readonly List<(RedeliveryLine Line,RedeliveryField Q,RedeliveryField W,WarehouseSource? Source)> fields=[];
    private readonly RedeliveryField reason;
    private readonly CheckBox originalStock=new(){Content="Tôi đã xác minh lại tồn tại nguồn gốc cho lượng và kg hiện tại",Margin=new Thickness(0,8,0,8)};
    private bool loaded,dirty,sourcesConsistent;
    private readonly bool justCreated;
    private bool CanEdit=>loaded&&saved.Status=="Draft"&&trip==null;
    private bool CanCancel=>loaded&&saved.Status!="Cancelled"&&(trip==null||trip.Status=="WaitingAssignment"&&trip.CurrentDriverId==null&&trip.WorkCompletedAt==null);
    public RedeliveryRecordWindow(ITripApiClient api,RedeliverySaved saved,Func<Task> changed,bool justCreated=false,Func<Window,bool>? confirmCancellation=null,RedeliveryRecord? context=null):base("Yêu cầu giao bổ sung",860,780)
    {
        this.api=api;this.saved=saved;this.changed=changed;this.justCreated=justCreated;this.context=context;
        reason=new RedeliveryField(new StackPanel(),"Lý do hủy hồ sơ *");
        Feedback.Text=$"{saved.RequestCode} · {RedeliveryPresentation.RequestStatus(saved.Status)} · Đang đọc hồ sơ…";
        Action("Lưu lượng nháp",Save,true,enabled:()=>CanEdit,icon:"Save24");
        Action("Kiểm tra và xác nhận sẵn sàng",async()=>
        {
            if(dirty){Feedback.Text="Lưu lượng nháp trước khi xác nhận sẵn sàng.";return;}
            if(!saved.OriginalStockConfirmed&&originalStock.IsChecked!=true){Feedback.Text="Lượng đã đổi; cần xác minh lại tồn tại nguồn gốc và đánh dấu xác nhận.";return;}
            saved=await api.ReadyRedeliveryAsync(saved.RequestId,new(saved.RowVersion,Guid.NewGuid(),ConfirmOriginalStock:originalStock.IsChecked==true),Token);await Refresh();await changed();
        },true,true,()=>CanEdit&&sourcesConsistent,icon:"Checkmark24");
        Action("Tạo chuyến / lập kế hoạch",async()=>
        {
            var editor=TripEditorFactory?.Invoke()??new TripEditorWindow(api,null,this.saved.RequestId);
            editor.Owner=this;editor.ShowDialog();
            if(ClosedAlready||editor.OwnerIsClosing)return;
            tripCreationUnverified|=editor.CreationOutcomeUnknown;
            if(editor.ResultTrip is {} result){knownCreatedTrip=trip=result;tripCreationUnverified=false;}
            try{await Refresh(dirty);if(!ClosedAlready)await changed();}
            catch(Exception e)
            {
                if(ClosedAlready)return;
                if(knownCreatedTrip!=null){trip=knownCreatedTrip;loaded=true;Feedback.Text=$"Chuyến {trip.TripCode} đã được xác nhận trên hệ thống. Chưa đọc lại được hồ sơ; tải lại để tiếp tục.";}
                else{tripCreationUnverified=true;Feedback.Text=TripErrorMessage.From(e)+$" Chưa xác minh được chuyến cho yêu cầu #{this.saved.RequestId}. Tải lại hồ sơ; không tạo lại.";}
                UpdateTripActions();
            }
        },primary:true,enabled:()=>loaded&&sourcesConsistent&&this.saved.Status=="ReadyForDispatch"&&trip==null&&!tripCreationUnverified,icon:"Add24");
        Action("Mở chuyến đã có",()=>{if(trip!=null)new TripDetailWindow(api,trip.Id,true){Owner=this}.Show();return Task.CompletedTask;},primary:true,enabled:()=>loaded&&trip!=null);
        Action("Tải lại hồ sơ",async()=>
        {
            await Refresh(dirty);
        },icon:"ArrowClockwise24");
        Action("Hủy hồ sơ",async()=>
        {
            if(!reason.Require("Nhập lý do hủy."))return;
            if(!(confirmCancellation?.Invoke(this)??MessageBox.Show(this,"Hủy hồ sơ và giải phóng lượng chưa thực hiện?","Hủy hồ sơ",MessageBoxButton.YesNo)==MessageBoxResult.Yes))return;
            saved=await api.CancelRedeliveryAsync(saved.RequestId,new(saved.RowVersion,Guid.NewGuid(),reason.Input.Text.Trim()),Token);await Refresh();await changed();
        },true,enabled:()=>CanCancel,icon:"Dismiss24");CloseAction();
        Loaded+=async(_,_)=>await Run(Refresh);
    }
    private Task Refresh()=>Refresh(false);
    private async Task Refresh(bool preserveEdits)
    {
        var entered=preserveEdits?fields.ToDictionary(f=>f.Line.SourceItemId,f=>(Q:f.Q.Input.Text,W:f.W.Input.Text)):null;
        loaded=false;UpdateActions();
        var current=await api.GetRequestForRedeliveryAsync(saved.RequestId,Token);
        var sources=await api.WarehouseSourcesAsync(Token);
        var trips=await api.ListAsync(Token);
        if(ClosedAlready)return;
        saved=current;trip=trips.FirstOrDefault(t=>t.RequestId==saved.RequestId)??knownCreatedTrip;
        sourcesConsistent=saved.Items is {Count:>0}&&saved.Items.All(line=>sources.SingleOrDefault(s=>s.ItemId==line.SourceItemId&&s.SourceKind==line.SourceKind) is {} source&&RedeliveryPresentation.StateKey(source) is 3 or 4);
        if(trip!=null)tripCreationUnverified=false;
        loaded=true;dirty=false;fields.Clear();Body.Children.Clear();
        var summary=RedeliveryUi.Section(Body,"Thông tin hồ sơ");
        summary.Children.Add(RedeliveryUi.Text($"{(justCreated&&saved.Status=="Draft"?"Đã tạo yêu cầu ":"")}{saved.RequestCode} · {RedeliveryPresentation.RequestStatus(saved.Status)}",19,true));
        var origin=sources.FirstOrDefault(s=>(saved.Items??[]).Any(i=>i.SourceItemId==s.ItemId&&i.SourceKind==s.SourceKind));
        var rootId=context?.RootRequestId??origin?.RootRequestId;var rootCode=context?.RootRequestCode??origin?.RootRequestCode;
        if(rootId is {} root){summary.Children.Add(RedeliveryUi.Text($"Giao bổ sung cho {rootCode} · {context?.Customer??origin?.Customer}"));summary.Children.Add(RedeliveryUi.Button("Mở yêu cầu gốc",()=>new Requests.TransportRequestDetailWindow(root){Owner=this}.Show()));}
        if(context!=null)summary.Children.Add(RedeliveryUi.Text($"Cha trực tiếp: {context.ParentRequestCode} · Chuyến nguồn: {context.SourceTripCode??"Chưa tạo"} · Chuyến bổ sung: {context.TripCode??"Chưa tạo"}"));
        if(saved.Items is {} items)summary.Children.Add(RedeliveryUi.Text($"Khối lượng đã đưa vào hồ sơ: {RedeliveryPresentation.Number(items.Sum(i=>i.WeightKg))} kg"));
        if(!sourcesConsistent&&saved.Status!="Cancelled")summary.Children.Add(RedeliveryUi.Text("Cần đối chiếu nguồn lượng/kg trước khi xác nhận sẵn sàng hoặc tạo chuyến. Có thể sửa nháp hoặc hủy khi đủ điều kiện; tải lại hồ sơ sau khi xử lý."));
        summary.Children.Add(RedeliveryUi.Text(trip!=null?$"{trip.TripCode} · {TripPresentation.Status(trip.Status)}. Mở chuyến để tiếp tục.":tripCreationUnverified?$"Chưa rõ kết quả tạo chuyến cho yêu cầu #{saved.RequestId}. Tải lại hồ sơ để đối chiếu danh sách; không tạo lại.":saved.Status=="Draft"?"Bước tiếp theo: kiểm tra hàng và địa điểm, lưu thay đổi rồi xác nhận sẵn sàng.":saved.Status=="ReadyForDispatch"?"Bước tiếp theo: tạo chuyến / lập kế hoạch, sau đó phân công trên chuyến.":"Mở chi tiết hồ sơ để theo dõi."));
        summary.Children.Add(RedeliveryUi.Button("Mở chi tiết hồ sơ",()=>new Requests.TransportRequestDetailWindow(saved.RequestId){Owner=this}.Show()));
        var goods=RedeliveryUi.Section(Body,"Nguồn và lượng / kg");
        originalStock.IsChecked=false;
        if(CanEdit&&!saved.OriginalStockConfirmed)
        {
            if(originalStock.Parent is Panel parent)parent.Children.Remove(originalStock);
            goods.Children.Add(RedeliveryUi.Text("Lượng/kg đã thay đổi: xác nhận tồn cũ đã mất hiệu lực. Xác minh lại với nguồn gốc trước khi sẵn sàng; không dùng xác nhận cũ cho lượng mới."));
            goods.Children.Add(originalStock);
        }
        foreach(var line in saved.Items??[])
        {
            var source=sources.SingleOrDefault(s=>s.ItemId==line.SourceItemId&&s.SourceKind==line.SourceKind);var panel=new StackPanel();goods.Children.Add(RedeliveryUi.Card(panel));
            if(source!=null&&RedeliveryPresentation.StateKey(source)==0)panel.Children.Add(RedeliveryUi.Text("Nguồn lượng/kg không nhất quán. Cần đối chiếu; sửa nháp hoặc hủy hợp lệ trước khi tiếp tục."));
            panel.Children.Add(RedeliveryUi.Text(source is null?$"Nguồn #{line.SourceItemId}":$"{source.CargoCode} · {source.CargoName} · {source.Unit}\nNguồn: {source.TripCode} / {source.RequestCode}\nGiao tới: {source.DeliveryAddress}",14,true));
            var row=new System.Windows.Controls.Primitives.UniformGrid{Columns=2};panel.Children.Add(row);
            var q=new RedeliveryField(row,$"Số lượng ({source?.Unit??"đơn vị nguồn"})",RedeliveryPresentation.Number(line.Quantity));
            var w=new RedeliveryField(row,"Khối lượng (kg)",RedeliveryPresentation.Number(line.WeightKg));
            if(CanEdit&&entered!=null&&entered.TryGetValue(line.SourceItemId,out var values))
            {q.Input.Text=values.Q;w.Input.Text=values.W;dirty=true;}
            foreach(var field in new[]{q,w}){field.Input.IsReadOnly=!CanEdit;field.Input.TextChanged+=(_,_)=>dirty=true;}
            fields.Add((line,q,w,source));
        }
        var cancellation=RedeliveryUi.Section(Body,"Hủy hồ sơ");
        // Reuse the labelled field without creating duplicate handlers.
        var wrapper=(FrameworkElement)reason.Input.Parent;((Panel)wrapper.Parent).Children.Remove(wrapper);cancellation.Children.Add(wrapper);wrapper.IsEnabled=CanCancel;
        cancellation.Children.Add(RedeliveryUi.Text(CanCancel?"Hủy cần lý do và xác nhận; tình trạng thực hiện được kiểm tra lại khi hủy.":saved.Status=="Cancelled"?"Hồ sơ đã hủy, không thể sửa hoặc hủy lại.":"Không thể hủy tại đây khi chuyến có phân công hoặc đã bắt đầu. Mở chuyến để kiểm tra/xử lý phân công."));
        if(!CanEdit)goods.Children.Add(RedeliveryUi.Text(trip!=null?"Không sửa lượng vì hồ sơ đã có chuyến.":"Chỉ sửa lượng khi hồ sơ còn Nháp và chưa có chuyến."));
        Feedback.Text=Unknown?"Đã đọc lại hồ sơ. Kết quả ghi trước đó cần đối chiếu; không gửi lại thao tác.":$"{saved.RequestCode} · {RedeliveryPresentation.RequestStatus(saved.Status)}{(dirty?". Đã giữ dữ liệu đang nhập; kiểm tra giới hạn nguồn mới trước khi lưu.":"")}";
        UpdateTripActions();
    }
    private void UpdateTripActions()
    {
        UpdateActions();
        foreach(var button in Actions.Children.OfType<Button>())
        {
            var show=(button.Content as string) switch
            {
                "Lưu lượng nháp" or "Kiểm tra và xác nhận sẵn sàng"=>CanEdit,
                "Tạo chuyến / lập kế hoạch"=>saved.Status=="ReadyForDispatch"&&trip==null&&!tripCreationUnverified,
                "Mở chuyến đã có"=>trip!=null,
                _=>true
            };
            button.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        }
    }
    private async Task Save()
    {
        var valid=true;var items=new List<RedeliveryLine>();
        foreach(var (line,q,w,source) in fields)
        {
            var ok=q.Decimal(out var quantity,source is null?null:source.AvailableQuantity+line.Quantity);ok=w.Decimal(out var weight,source?.AvailableWeightKg+line.WeightKg)&&ok;valid&=ok;
            if(ok&&source!=null)valid&=RedeliveryField.Balance(q,w,source.AvailableQuantity+line.Quantity-quantity,source.AvailableWeightKg+line.WeightKg-weight);
            items.Add(line with{Quantity=quantity,WeightKg=weight});
        }
        if(!valid){Feedback.Text="Kiểm tra lượng/kg của từng lô.";return;}
        saved=await api.ResizeRedeliveryAsync(saved.RequestId,new(saved.RowVersion,Guid.NewGuid(),items),Token);await Refresh();await changed();
    }
}
