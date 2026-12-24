using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

internal sealed class TripFailurePanel : UserControl,IDisposable
{
    private readonly StackPanel body=new(){Margin=new(16)};
    private readonly ITripApiClient api;
    private readonly long id;
    private readonly Func<bool> confirm;
    private readonly Action<long>? openIncident;
    private readonly Func<Task>? changed;
    private CancellationTokenSource? lifetime;
    private bool busy;
    internal TripFailurePanel(ITripApiClient api,long id,Action<long>? openIncident=null,Func<Task>? changed=null,Func<bool>? confirm=null)
    {
        this.api=api;this.id=id;this.openIncident=openIncident;this.changed=changed;
        this.confirm=confirm??(()=>MessageBox.Show(Window.GetWindow(this),
            "Kết thúc chuyến hiện tại bằng Giao thất bại? Thao tác không xác nhận giao đủ, không đóng yêu cầu và không tự tạo giao bổ sung. Hàng còn giữ vẫn phải bàn giao Kho hợp lệ.",
            "Kết thúc chuyến thất bại",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes);
        TripDetailUi.Install(this);
        Content = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Loaded+=async(_,_)=>{if(lifetime!=null)return;lifetime=new();await LoadAsync(lifetime.Token);};
        Unloaded+=(_,_)=>Dispose();
    }
    public void Dispose(){var old=lifetime;lifetime=null;old?.Cancel();old?.Dispose();}
    private bool Current(CancellationToken ct)=>lifetime!=null&&!ct.IsCancellationRequested;
    private void Text(string value) => body.Children.Add(TripDetailUi.Text(value));
    private Button Button(string label, string icon, Func<Task> action, bool primary = false)
    {
        var button=new Button{Content=label,Margin=new(0,8,0,8),HorizontalAlignment=HorizontalAlignment.Left};
        TripDetailUi.Button(button, icon, primary);
        button.Click+=async(_,_)=>{if(busy)return;busy=true;foreach(var b in body.Children.OfType<Button>())b.IsEnabled=false;
            try{await action();}catch(OperationCanceledException){}catch(Exception e){if(lifetime!=null){body.Children.Clear();Text(TripErrorMessage.From(e)+" Tải lại để xác minh; không tự gửi lại với phiên bản mới.");Reload();}}
            finally{busy=false;if(lifetime!=null)foreach(var b in body.Children.OfType<Button>())b.IsEnabled=true;}};
        body.Children.Add(button);return button;
    }
    private void Reload()=>Button("Tải lại căn cứ", "ArrowClockwise24", ()=>LoadAsync(lifetime!.Token));
    private async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            var check=await api.FailureCheckAsync(id,ct);if(!Current(ct))return;
            body.Children.Clear();
            body.Children.Add(new TextBlock
            {
                Text = "Kết thúc chuyến do sự cố",
                Style = (Style)FindResource("TripDetailHeading")
            });
            if(check.FailedAt!=null)Text($"Giao thất bại · {TripPresentation.Time(check.FailedAt)} · Quản trị viên #{check.FailedByAccountId} · Căn cứ sự cố #{check.FailureIncidentId}");
            Text("Sự cố và trạng thái chuyến được xử lý riêng. Báo cáo không tự kết thúc chuyến. Hàng chưa lấy vẫn ở nguồn gốc; hàng trên xe chỉ thành nguồn Kho sau bàn giao và xác nhận.");
            foreach(var incident in check.Incidents)
            {
                Text($"Sự cố #{incident.Id} · {TripPresentation.Time(incident.ReportedAt)} · Không thể tiếp tục\n{incident.Description}");
                if(openIncident!=null)Button("Mở chi tiết sự cố #"+incident.Id, "Open24", ()=>{openIncident(incident.Id);return Task.CompletedTask;});
                if(check.CanFail)
                {
                    // Capture the exact read version and incident. Never silently refresh a write basis.
                    var command=new FailTripCommand(check.RowVersion,Guid.NewGuid(),incident.Id);
                    Button("Kết thúc chuyến thất bại", "Warning24", async()=>
                    {
                        if(!confirm()||!Current(ct))return;
                        await api.FailAsync(id,command,ct);if(!Current(ct))return;
                        await LoadAsync(ct);if(changed!=null&&Current(ct))await changed();
                    }, primary: true);
                }
            }
            if(!check.CanFail&&check.FailedAt==null)Text(string.Join("\n",check.Issues));
            Reload();
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception e){if(Current(ct)){body.Children.Clear();Text(TripErrorMessage.From(e));Reload();}}
    }
}
