using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public static class RedeliveryPresentation
{
    private static readonly CultureInfo Vietnamese=CultureInfo.GetCultureInfo("vi-VN");
    public static string Number(decimal value)=>value.ToString("0.############################",Vietnamese);
    // No thousands separators: both keyboard decimal separators are accepted, never reinterpreted as grouping.
    public static bool TryNumber(string text,out decimal value)=>decimal.TryParse(text.Trim().Replace(',', '.'),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out value);
    public static DateTimeOffset? Desired(DateTime? date,int hour,int minute)=>date is null?null:new DateTimeOffset(DateTime.SpecifyKind(date.Value.Date.AddHours(hour).AddMinutes(minute),DateTimeKind.Unspecified),TimeSpan.FromHours(7));
    public static int StateKey(WarehouseSource s)
    {
        if(s.Status is "HandedOver" or "Pending")return 1;
        if(s.Status!="Confirmed")return 0;
        if(s.Quantity<=0||s.ReservedQuantity<0||s.ReservedQuantity>s.Quantity||s.ReservedWeightKg<0||s.WeightKg is {} w && s.ReservedWeightKg>w)return 0;
        if(s.WeightKg is null)return 2;
        if(s.AvailableQuantity==0 && s.AvailableWeightKg==0)return 4;
        return s.AvailableQuantity>0 && s.AvailableWeightKg>0?3:0;
    }
    public static string State(WarehouseSource s)=> (s.SourceKind=="Uncollected"?"Chưa lấy · tại nguồn gốc · ":"")+ (StateKey(s) switch {1=>"Chờ xác nhận Kho",2=>"Thiếu thông tin kg",3=>"Có thể lập yêu cầu bổ sung",4=>"Đã đưa hết vào hồ sơ bổ sung",_=>"Lượng/kg không nhất quán. Cần kiểm tra nguồn."});
    public static string? SelectionReason(IReadOnlyList<WarehouseSource> sources)
    {
        if(sources.Count==0)return "Chọn nguồn hàng để xem chi tiết hoặc tạo yêu cầu giao bổ sung";
        if(sources.Select(s=>s.RequestId).Distinct().Count()!=1)return "Chỉ chọn các nguồn cùng yêu cầu cha để tạo hồ sơ; bỏ chọn nguồn khác yêu cầu.";
        if(sources.Select(s=>s.SourceKind).Distinct().Count()!=1||sources.Where(s=>s.SourceKind=="Uncollected").Select(s=>s.PickupStopId).Distinct().Count()>1)
            return "Chọn cùng loại nguồn và cùng điểm lấy; hàng chưa lấy không nhập Kho.";
        var blocked=sources.FirstOrDefault(s=>StateKey(s)!=3);
        return blocked is null?null:$"{blocked.CargoCode}: {State(blocked)}.";
    }
    public static string RequestStatus(string value)=>value switch {"Draft"=>"Nháp","ReadyForDispatch"=>"Sẵn sàng điều phối","Dispatched"=>"Đã điều phối","Cancelled"=>"Đã hủy","Approved"=>"Đã duyệt","InProgress"=>"Đang thực hiện","Completed"=>"Đã hoàn thành","Closed"=>"Đã đóng",_=>value};
}

public sealed record RedeliverySourceRow(WarehouseSource Source)
{
    public string Customer=>Source.Customer;
    public string Cargo=>$"{Source.CargoName} · {Source.CargoCode}";
    public string TripCode=>Source.TripCode;
    public string Address=>Source.DeliveryAddress;
    public string Available=>Source.Status!="Confirmed"?"Chờ xác nhận":$"{RedeliveryPresentation.Number(Source.AvailableQuantity)} {Source.Unit} / {(Source.AvailableWeightKg is {} kg?RedeliveryPresentation.Number(kg)+" kg":"Chưa có kg")}";
    public string Reserved=>$"{RedeliveryPresentation.Number(Source.ReservedQuantity)} {Source.Unit}";
    public string State=>RedeliveryPresentation.State(Source);
    public Brush BadgeBrush=>RedeliveryPresentation.StateKey(Source) switch {3=>Brushes.Honeydew,4=>Brushes.AliceBlue,_=>Brushes.Cornsilk};
}

internal static class RedeliveryUi
{
    public static Brush Background=>new SolidColorBrush(Color.FromRgb(245,247,251));
    public static void Resources(ResourceDictionary resources)
    {
        resources.MergedDictionaries.Add(new(){Source=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/Resources/FluentWorkspace.xaml")});
        resources.MergedDictionaries.Add(new(){Source=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/Views/Requests/RequestStyles.xaml")});
    }
    public static TextBlock Text(string text,double size=13,bool bold=false)=>new(){Text=text,FontSize=size,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,Foreground=new SolidColorBrush(Color.FromRgb(51,65,85)),TextWrapping=TextWrapping.Wrap,Margin=new(0,4,0,6)};
    public static Border Card(UIElement child)=>new(){Child=child,Background=Brushes.White,BorderBrush=new SolidColorBrush(Color.FromRgb(220,228,239)),BorderThickness=new(1),CornerRadius=new(8),Padding=new(14),Margin=new(0,0,0,10)};
    public static Button Button(string label,Action action,bool primary=false,string icon="Open24")
    {
        var button=new Button{Content=label,Tag=Enum.Parse<global::Wpf.Ui.Controls.SymbolRegular>(icon),MinHeight=38,Padding=new(14,0,14,0),Margin=new(0,0,8,6),HorizontalAlignment=HorizontalAlignment.Left};
        button.SetResourceReference(FrameworkElement.StyleProperty,primary?"WorkspacePrimaryButton":"RequestListToolbarButton");
        button.Click+=(_,_)=>action(); return button;
    }
    public static StackPanel Section(Panel parent,string title)
    {
        var panel=new StackPanel();panel.Children.Add(Text(title,17,true)); parent.Children.Add(Card(panel));return panel;
    }
}

// Each child window owns its cancellation and submission state, independent of the list's lifetime.
public abstract class RedeliveryWindow : Window
{
    protected readonly StackPanel Body=new();
    protected readonly WrapPanel Actions=new();
    protected readonly TextBlock Feedback=RedeliveryUi.Text("");
    private readonly Grid layout=new();
    private readonly TextBlock heading;
    private readonly StackPanel footer;
    private CancellationTokenSource? lifetime=new();
    private readonly List<(Button Button,bool Write,Func<bool>? Enabled)> buttons=[];
    protected CancellationToken Token { get; }
    protected bool ClosedAlready { get; private set; }
    protected bool Busy { get; private set; }
    protected bool Unknown { get; private set; }
    protected RedeliveryWindow(string title,double width=820,double height=740)
    {
        Token=lifetime.Token; Title=title; Width=width; Height=height; MinWidth=600; MinHeight=420; WindowStartupLocation=WindowStartupLocation.CenterOwner;
        RedeliveryUi.Resources(Resources);Background=RedeliveryUi.Background;
        var root=layout; root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});Content=root;
        heading=RedeliveryUi.Text(title,23,true);heading.Margin=new(22,16,22,12);root.Children.Add(heading);
        var scroll=new ScrollViewer{Content=Body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Padding=new(22,0,22,8)};Grid.SetRow(scroll,1);root.Children.Add(scroll);
        footer=new StackPanel{Margin=new(22,10,22,12)}; footer.Children.Add(Feedback);footer.Children.Add(Actions);Grid.SetRow(footer,2);root.Children.Add(footer);
        Closed+=(_,_)=>{ClosedAlready=true;var stopped=lifetime;lifetime=null;if(stopped!=null)try{stopped.Cancel();}finally{stopped.Dispose();}};
    }
    // Opt-in layout for source details; other redelivery forms keep their existing layout.
    protected TextBlock ConfigureDetailLayout(string subtitle)
    {
        layout.Children.Remove(heading);
        heading.Margin=new(0,0,0,4);
        var caption=RedeliveryUi.Text(subtitle,14);caption.Foreground=new SolidColorBrush(Color.FromRgb(100,116,139));caption.Margin=new(0);
        var header=new StackPanel{Margin=new(22,18,22,16)};header.Children.Add(heading);header.Children.Add(caption);layout.Children.Add(header);

        footer.Children.Clear();layout.Children.Remove(footer);
        var contents=new Grid();contents.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});contents.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        contents.RowDefinitions.Add(new(){Height=GridLength.Auto});contents.RowDefinitions.Add(new(){Height=GridLength.Auto});
        Feedback.Margin=new(0,0,16,0);Feedback.VerticalAlignment=VerticalAlignment.Center;
        Actions.HorizontalAlignment=HorizontalAlignment.Right;Actions.VerticalAlignment=VerticalAlignment.Center;
        contents.Children.Add(Feedback);contents.Children.Add(Actions);
        var bar=new Border{Background=Brushes.White,BorderBrush=new SolidColorBrush(Color.FromRgb(220,228,239)),BorderThickness=new(0,1,0,0),Padding=new(22,12,14,8),Child=contents};
        void Reflow()
        {
            var narrow=(ActualWidth>0?ActualWidth:Width)<980;
            Grid.SetColumn(Actions,narrow?0:1);Grid.SetRow(Actions,narrow?1:0);Grid.SetColumnSpan(Actions,narrow?2:1);
            Grid.SetColumnSpan(Feedback,narrow?2:1);Feedback.Margin=narrow?new(0,0,0,8):new(0,0,16,0);
        }
        Grid.SetRow(bar,2);layout.Children.Add(bar);SizeChanged+=(_,e)=>{if(e.WidthChanged)Reflow();};Reflow();
        return caption;
    }
    protected Button Action(string text,Func<Task> action,bool write=false,bool primary=false,Func<bool>? enabled=null,string icon="Open24")
    {
        var b=RedeliveryUi.Button(text,async()=>{if(enabled?.Invoke()==false)return;await Run(action,write);},primary,icon);buttons.Add((b,write,enabled));Actions.Children.Add(b);UpdateActions();return b;
    }
    protected void UpdateActions() { foreach(var (b,write,enabled) in buttons)b.IsEnabled=!Busy && !(write&&Unknown) && (enabled?.Invoke()??true); }
    protected virtual void ShowFieldErrors(IReadOnlyDictionary<string,string[]> errors){}
    protected async Task Run(Func<Task> action,bool write=false)
    {
        if(Busy||ClosedAlready||write&&Unknown)return;Busy=true;UpdateActions();
        try { await action(); }
        catch(OperationCanceledException) when(Token.IsCancellationRequested) { }
        catch(Exception e)
        {
            if(ClosedAlready)return;
            if(e is AuthenticationApiException{ValidationErrors:{} errors})ShowFieldErrors(errors);
            Unknown|=write && (e is AuthenticationApiException{OutcomeUnknown:true} or AuthenticationApiException{IsTimeout:true} or System.Net.Http.HttpRequestException or TaskCanceledException);
            Feedback.Text=TripErrorMessage.From(e)+(Unknown?" Chưa rõ kết quả ghi. Không gửi lại; tải lại nguồn/hồ sơ để đối chiếu trước khi thao tác tiếp.":" Dữ liệu nhập được giữ lại. Có thể tải lại căn cứ.");
        }
        finally {Busy=false;if(!ClosedAlready)UpdateActions();}
    }
    protected void CloseAction(string label="Đóng")=>Action(label,()=>{Close();return Task.CompletedTask;},icon:"Dismiss24");
}

internal sealed class RedeliveryField
{
    internal static bool Balance(RedeliveryField quantity,RedeliveryField weight,decimal remainingQuantity,decimal? remainingWeight)
    {
        var valid=remainingWeight is {} kg&&WarehouseRedeliveryRules.ValidBalance(remainingQuantity,kg);
        quantity.Check(valid,WarehouseRedeliveryRules.BalanceMessage);weight.Check(valid,WarehouseRedeliveryRules.BalanceMessage);return valid;
    }
    public TextBox Input { get; }=new();
    private readonly TextBlock error=new();
    public RedeliveryField(Panel parent,string label,string value="",string? hint=null)
    {
        var wrap=new StackPanel{Margin=new(0,0,12,8)};var caption=RedeliveryUi.Text(label,13,true);caption.SetResourceReference(FrameworkElement.StyleProperty,"FieldLabel");wrap.Children.Add(caption);
        Input.Text=value;wrap.Children.Add(Input);error.SetResourceReference(FrameworkElement.StyleProperty,"FieldError");wrap.Children.Add(error);
        if(hint!=null)wrap.Children.Add(RedeliveryUi.Text(hint,12));parent.Children.Add(wrap);
    }
    public bool Require(string message) {error.Text=string.IsNullOrWhiteSpace(Input.Text)?message:"";return error.Text.Length==0;}
    public bool Check(bool valid,string message) {error.Text=valid?"":message;if(!valid)Input.BringIntoView();return valid;}
    public bool Decimal(out decimal value,decimal? maximum=null,bool optional=false)
    {
        value=0;if(optional&&string.IsNullOrWhiteSpace(Input.Text)){error.Text="";return true;}
        var valid=RedeliveryPresentation.TryNumber(Input.Text,out value)&&value>0&&value<=99999999999.999m&&decimal.Round(value,3)==value&&(!maximum.HasValue||value<=maximum.Value);
        error.Text=valid?"":maximum.HasValue?$"Nhập số dương, tối đa {RedeliveryPresentation.Number(maximum.Value)}, không quá 3 chữ số thập phân.":"Nhập số dương hợp lệ, không quá 3 chữ số thập phân (ví dụ 2,5).";
        if(!valid)Input.BringIntoView();return valid;
    }
}
