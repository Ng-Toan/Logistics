using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public sealed class TripCompletionPanel : UserControl, IDisposable
{
    private readonly ITripApiClient api;
    private readonly long tripId;
    private readonly Func<bool> confirm;
    private readonly StackPanel body=new(){Margin=new(16)};
    private CancellationTokenSource? lifetime;
    private int generation,revision;
    private bool busy,unknown,writePending,uncertainCompletion;
    private TripCompletionCheck? check;

    public TripCompletionPanel(ITripApiClient api,long id,Func<bool>? confirmCompletion=null)
    {
        this.api=api;tripId=id;
        confirm=confirmCompletion??(()=>MessageBox.Show(Window.GetWindow(this),"Xác nhận đã kiểm tra kết quả và hoàn tất vận hành chuyến?","Hoàn tất chuyến",MessageBoxButton.YesNo)==MessageBoxResult.Yes);
        Resources.MergedDictionaries.Add(new(){Source=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/Resources/FluentWorkspace.xaml")});
        Content=new ScrollViewer{Content=body};
        Loaded+=async(_,_)=>await StartAsync();
        Unloaded+=(_,_)=>Stop();
    }
    private async Task StartAsync()
    {
        if(lifetime!=null)return;
        lifetime=new();generation++;check=null;body.Children.Clear();Text("Đang tải kiểm tra hoàn tất…");
        await RunAsync(generation,lifetime.Token,LoadAsync);
    }
    private bool Current(int epoch,CancellationToken token)=>lifetime!=null&&epoch==generation&&!token.IsCancellationRequested;
    // Detach first: Unloaded, owner Closed and Dispose can safely arrive more than once.
    private void Stop()
    {
        var stopped=lifetime;lifetime=null;generation++;revision++;busy=false;
        if(writePending)unknown=uncertainCompletion=true; // Cancellation is not proof that a write rolled back.
        if(stopped==null)return;
        try{stopped.Cancel();}finally{stopped.Dispose();}
    }
    public void Dispose()=>Stop();
    private async Task RunAsync(int epoch,CancellationToken token,Func<int,CancellationToken,Task> action,bool writing=false)
    {
        if(!Current(epoch,token)||busy||writing&&(unknown||writePending))return;
        busy=true;
        foreach(var b in body.Children.OfType<Button>())b.IsEnabled=false;
        try{await action(epoch,token);}
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception e)
        {
            if(!Current(epoch,token))return;
            if(writing)
            {
                unknown=true;
                uncertainCompletion|=e is not AuthenticationApiException error||error.OutcomeUnknown||error.IsTimeout||error.StatusCode==null||(int?)error.StatusCode>=500;
            }
            body.Children.Clear();Text(TripErrorMessage.From(e)+(writing?" Chưa rõ kết quả hoàn tất; tải lại để xác minh trước khi thao tác tiếp.":" Tải lại kiểm tra để thử đọc dữ liệu mới."));
            Reload();
        }
        finally
        {
            if(Current(epoch,token))
            {
                busy=false;
                foreach(var b in body.Children.OfType<Button>())b.IsEnabled=true;
            }
        }
    }
    private async Task LoadAsync(int epoch,CancellationToken token)
    {
        var current=++revision;
        var loaded=await api.CompletionAsync(tripId,token);
        if(!Current(epoch,token)||current!=revision)return;
        check=loaded;
        if(loaded.CompletedAt!=null)unknown=uncertainCompletion=false;
        else unknown=writePending||uncertainCompletion;
        Render();
        try
        {
            var p=await api.ExecutionAsync(tripId,token);
            if(!Current(epoch,token)||current!=revision)return;
            Text("Hàng cần xử lý tiếp");
            foreach(var c in p.Stops.SelectMany(s=>s.Cargo).DistinctBy(c=>c.Id))
                Text($"{c.Code} · {c.Name}\nChưa lấy tại nguồn gốc: {c.ExpectedQuantity-c.CollectedQuantity} {c.Unit} / {c.ExpectedWeightKg-c.CollectedWeightKg} kg (không phải tồn Kho).\nĐã lấy chưa giao: {c.CollectedQuantity-c.DeliveredQuantity} {c.Unit} / {c.CollectedWeightKg-c.DeliveredWeightKg} kg.");
            if(p.Handover is {} h)Text($"Bàn giao: {h.Status switch{"Confirmed"=>"Đã xác nhận Kho","HandedOver"=>"Chờ xác nhận Kho",_=>"Đang bàn giao"}} · Kho xác nhận: {TripPresentation.Time(h.ConfirmedAt)}");
            body.Children.Add(Action("Mở Quản lý giao bổ sung",(_,_)=>
            {
                new Window{Owner=Window.GetWindow(this),Title="Quản lý giao bổ sung",Width=1280,Height=800,Content=new RedeliveryView(api)}.Show();return Task.CompletedTask;
            }));
        }
        catch(Exception) when(!Current(epoch,token)||current!=revision) { }
        catch(Exception){Text("Chưa đọc được tóm tắt hàng. Xem tab Thực hiện / bằng chứng / kho hoặc tải lại kiểm tra.");}
    }
    private void Text(string text)=>body.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,6)});
    private void Reload()=>body.Children.Add(Action("Tải lại kiểm tra",LoadAsync));
    private Button Action(string text,Func<int,CancellationToken,Task> action,bool writing=false)
    {
        var epoch=generation;var token=lifetime!.Token;
        var b=new Button{Content=text,Margin=new(0,6,8,6),HorizontalAlignment=HorizontalAlignment.Left,Tag=Enum.Parse<global::Wpf.Ui.Controls.SymbolRegular>(text.StartsWith("Tải lại")?"ArrowClockwise24":text.StartsWith("Mở")?"Open24":"Checkmark24")};
        b.SetResourceReference(StyleProperty,"WorkspaceToolbarButton");
        b.Click+=async(_,_)=>await RunAsync(epoch,token,action,writing);return b;
    }
    private void Render()
    {
        body.Children.Clear();if(check==null)return;
        Text("Kiểm tra kết quả và hoàn tất chuyến");Text("Kết quả giao hàng: "+TripOutcome.Label(check.DeliveryOutcome));Text("Tài xế đã thực hiện: "+(check.PerformedDriverName??"Chưa xác định"));Text($"Hoàn tất nhiệm vụ: {TripPresentation.Time(check.WorkCompletedAt)}");
        if(check.CompletedAt!=null)Text($"Đã hoàn thành: {TripPresentation.Time(check.CompletedAt)} · {check.CompletedByName??(check.CompletedByAccountId is {} actor?$"Admin #{actor}":"Chưa xác định người hoàn tất")}");
        Text(check.Issues.Count==0?"Đã đạt các điều kiện kết quả, bằng chứng và xác nhận Kho (nếu có hàng).":string.Join("\n",check.Issues.Select(i=>"• "+i)));
        Text("Xem kết quả từng lô/điểm và bằng chứng tại tab Thực hiện / bằng chứng / kho. Hoàn tất vận hành không duyệt quãng đường, chi phí hoặc đóng hợp đồng.");
        if(unknown||writePending)Text("Kết quả lần ghi trước cần được xác minh. Tải lại kiểm tra sau khi request kết thúc; không gửi hoàn tất lần nữa.");
        Reload();
        if(check.CanComplete&&!unknown&&!writePending)
        {
            var version=check.RowVersion;
            body.Children.Add(Action("Hoàn tất chuyến",async(epoch,token)=>
            {
                if(!confirm()||!Current(epoch,token))return;
                writePending=true;
                try
                {
                    await api.CompleteAsync(tripId,new(version,Guid.NewGuid()),token);
                    if(!Current(epoch,token))return;
                    writePending=false;await LoadAsync(epoch,token);
                }
                finally{writePending=false;}
            },true));
        }
    }
}
