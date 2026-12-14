using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class RedeliveryCreateWindow : RedeliveryWindow
{
    private readonly ITripApiClient api;
    private readonly List<SourceFields> lines=[];
    private readonly RedeliveryField contact,phone;
    private readonly DatePicker date=new(){MinHeight=36,Width=180};
    private readonly ComboBox hour=new(){ItemsSource=Enumerable.Range(0,24).Select(x=>x.ToString("00")),SelectedIndex=8,Width=80};
    private readonly ComboBox minute=new(){ItemsSource=Enumerable.Range(0,60).Select(x=>x.ToString("00")),SelectedIndex=0,Width=80};
    private readonly Guid command=Guid.NewGuid();
    private readonly CheckBox originalStock=new(){Content="Đã xác minh hàng chưa lấy còn tại nguồn gốc",Margin=new(0,10,0,10)};
    private bool savedSuccessfully;
    private sealed record SourceFields(StackPanel Panel,TextBlock Limits,RedeliveryField Quantity,RedeliveryField Kg,RadioButton Whole,RadioButton Partial)
    { public required WarehouseSource Source {get;set;} }

    public RedeliveryCreateWindow(ITripApiClient api,IReadOnlyList<WarehouseSource> sources,Func<RedeliverySaved,Task> created):base("Tạo yêu cầu giao bổ sung",860,780)
    {
        this.api=api;
        Body.Children.Add(RedeliveryUi.Text("Chọn hàng → Tạo yêu cầu → Xác nhận sẵn sàng → Tạo chuyến và phân công",14,true));
        Body.Children.Add(RedeliveryUi.Text("Các bước được thực hiện riêng. Tạo yêu cầu sẽ lưu hồ sơ Nháp.",12));
        var goods=RedeliveryUi.Section(Body,"A. Hàng cần giao");
        foreach(var source in sources)
        {
            var panel=new StackPanel();goods.Children.Add(RedeliveryUi.Card(panel));
            panel.Children.Add(RedeliveryUi.Text($"{source.CargoCode} · {source.CargoName} · {source.Unit}",15,true));
            var limits=RedeliveryUi.Text("");panel.Children.Add(limits);
            var modes=new WrapPanel();var group=Guid.NewGuid().ToString();
            var whole=new RadioButton{Content="Toàn bộ",GroupName=group,IsChecked=true,Margin=new(0,6,24,12)};
            var partial=new RadioButton{Content="Một phần",GroupName=group,Margin=new(0,6,0,12)};modes.Children.Add(whole);modes.Children.Add(partial);panel.Children.Add(modes);
            var fields=new System.Windows.Controls.Primitives.UniformGrid{Columns=2};panel.Children.Add(fields);
            var q=new RedeliveryField(fields,$"Số lượng ({source.Unit})",RedeliveryPresentation.Number(source.AvailableQuantity));
            var kg=new RedeliveryField(fields,"Khối lượng (kg)",source.AvailableWeightKg is {} w?RedeliveryPresentation.Number(w):"");
            q.Input.IsReadOnly=true;kg.Input.IsReadOnly=true;
            var line=new SourceFields(panel,limits,q,kg,whole,partial){Source=source};lines.Add(line);UpdateLimit(line);
            whole.Checked+=(_,_)=>{q.Input.IsReadOnly=kg.Input.IsReadOnly=true;q.Input.Text=RedeliveryPresentation.Number(line.Source.AvailableQuantity);kg.Input.Text=line.Source.AvailableWeightKg is {} current?RedeliveryPresentation.Number(current):"";};
            partial.Checked+=(_,_)=>{q.Input.IsReadOnly=kg.Input.IsReadOnly=false;kg.Input.Clear();};
        }
        var locations=RedeliveryUi.Section(Body,"B. Điểm lấy / giao");
        locations.Children.Add(RedeliveryUi.Text(sources[0].SourceKind=="Uncollected"?"Lấy tại nguồn gốc: "+sources[0].PickupAddress:"Lấy tại: Kho công ty. Giữ địa điểm đã xác minh theo nguồn hàng."));
        if(sources[0].SourceKind=="Uncollected")locations.Children.Add(originalStock);
        foreach(var source in sources)locations.Children.Add(RedeliveryUi.Text($"{source.CargoCode} → {source.DeliveryAddress}"));
        var contacts=new System.Windows.Controls.Primitives.UniformGrid{Columns=2};locations.Children.Add(contacts);
        var original=sources[0].SourceKind=="Uncollected";
        contact=new RedeliveryField(contacts,original?"Người liên hệ tại điểm lấy gốc":"Người liên hệ tại Kho *");
        phone=new RedeliveryField(contacts,original?"Điện thoại tại điểm lấy gốc":"Điện thoại tại Kho *");
        if(original)
        {
            contact.Input.Text=sources[0].OriginalPickupContactName??"";phone.Input.Text=sources[0].OriginalPickupContactPhone??"";
            contact.Input.IsReadOnly=phone.Input.IsReadOnly=true;
        }
        var time=RedeliveryUi.Section(Body,"C. Giờ giao mong muốn (không bắt buộc)");
        var picker=new WrapPanel();time.Children.Add(picker);picker.Children.Add(date);picker.Children.Add(RedeliveryUi.Text("  Giờ  "));picker.Children.Add(hour);picker.Children.Add(RedeliveryUi.Text(" : "));picker.Children.Add(minute);
        time.Children.Add(RedeliveryUi.Text("Giờ Việt Nam (UTC+7). Bỏ trống ngày nếu chưa có giờ mong muốn; đây chưa phải giờ kế hoạch.",12));
        Action("Tạo yêu cầu giao bổ sung",async()=>
        {
            var reason=RedeliveryPresentation.SelectionReason(lines.Select(l=>l.Source).ToArray());if(reason!=null){Feedback.Text=reason;return;}
            if(lines[0].Source.SourceKind=="Uncollected"&&originalStock.IsChecked!=true){Feedback.Text="Cần xác minh hàng còn tại nguồn gốc.";return;}
            var valid=contact.Check(WarehouseRedeliveryRules.ValidContactName(contact.Input.Text),WarehouseRedeliveryRules.ContactNameMessage);valid=phone.Check(Logistics.Contracts.TransportRequests.VietnamContactPhone.IsValid(phone.Input.Text),Logistics.Contracts.TransportRequests.VietnamContactPhone.Message)&&valid;
            var items=new List<RedeliveryLine>();
            foreach(var line in lines)
            {
                var ok=line.Quantity.Decimal(out var q,line.Source.AvailableQuantity);ok=line.Kg.Decimal(out var w,line.Source.AvailableWeightKg)&&ok;valid&=ok;
                if(ok)valid&=RedeliveryField.Balance(line.Quantity,line.Kg,line.Source.AvailableQuantity-q,line.Source.AvailableWeightKg-w);
                items.Add(new(line.Source.ItemId,line.Source.RowVersion,q,w,SourceKind:line.Source.SourceKind));
            }
            if(!valid){Feedback.Text="Kiểm tra các trường được đánh dấu.";return;}
            var saved=await api.CreateRedeliveryAsync(new(command,lines[0].Source.RequestId,items,RedeliveryPresentation.Desired(date.SelectedDate,hour.SelectedIndex,minute.SelectedIndex),contact.Input.Text.Trim(),phone.Input.Text.Trim(),originalStock.IsChecked==true),Token);
            savedSuccessfully=true;
            if(ClosedAlready)return;
            Feedback.Text=$"Đã tạo yêu cầu {saved.RequestCode} · {RedeliveryPresentation.RequestStatus(saved.Status)}.";
            await created(saved);if(!ClosedAlready)Close();
        },true,true,()=>!savedSuccessfully,icon:"Add24");
        Action("Tải lại nguồn",Refresh,enabled:()=>!savedSuccessfully,icon:"ArrowClockwise24");CloseAction("Hủy");
    }
    protected override void ShowFieldErrors(IReadOnlyDictionary<string,string[]> errors)
    {
        foreach(var (field,messages) in errors)
        {
            var name=field.Split('.').Last();
            if(name.Equals(nameof(CreateRedelivery.PickupContactName),StringComparison.OrdinalIgnoreCase))contact.Check(false,string.Join(" ",messages.Select(m=>TripErrorMessage.Safe(m))));
            if(name.Equals(nameof(CreateRedelivery.PickupContactPhone),StringComparison.OrdinalIgnoreCase))phone.Check(false,string.Join(" ",messages.Select(m=>TripErrorMessage.Safe(m))));
        }
    }
    private static void UpdateLimit(SourceFields line)=>line.Limits.Text=$"Còn được chọn: {RedeliveryPresentation.Number(line.Source.AvailableQuantity)} {line.Source.Unit} / {(line.Source.AvailableWeightKg is {} w?RedeliveryPresentation.Number(w):"Chưa có thông tin")} kg";
    private async Task Refresh()
    {
        var sources=await api.WarehouseSourcesAsync(Token);if(ClosedAlready)return;
        foreach(var line in lines)
        {
            var current=sources.SingleOrDefault(s=>s.ItemId==line.Source.ItemId&&s.SourceKind==line.Source.SourceKind);
            if(current==null){line.Limits.Text="Nguồn không còn khả dụng. Giữ dữ liệu để đối chiếu.";line.Source=line.Source with{Status="Unavailable"};continue;}
            line.Source=current;UpdateLimit(line);
            // Preserve every entered field; validate again against the latest source on submit.
            if(line.Whole.IsChecked==true && (!RedeliveryPresentation.TryNumber(line.Quantity.Input.Text,out var q)||q!=current.AvailableQuantity||!RedeliveryPresentation.TryNumber(line.Kg.Input.Text,out var kg)||kg!=current.AvailableWeightKg))
            {
                var enteredKg=line.Kg.Input.Text;
                line.Partial.IsChecked=true;line.Kg.Input.Text=enteredKg;
            }
        }
        Feedback.Text=Unknown?"Chưa rõ kết quả lần tạo trước. Nguồn đã được tải lại; đối chiếu hồ sơ từ lịch sử nguồn, không gửi lại.":"Đã tải lại nguồn. Dữ liệu nhập được giữ nguyên; kiểm tra giới hạn mới trước khi tạo.";
    }
}
