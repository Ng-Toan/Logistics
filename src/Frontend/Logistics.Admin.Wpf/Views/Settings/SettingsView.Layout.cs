using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Settings;

public partial class SettingsView
{
    private sealed record FieldEntry(TextBox Input,TextBlock Error,int Tab);
    private readonly Dictionary<string,FieldEntry> _fields=[];
    private readonly Image _preview=new(){Width=100,Height=90,Stretch=Stretch.Uniform,HorizontalAlignment=HorizontalAlignment.Center};
    private readonly TextBlock _logoInfo=new(){FontSize=12,Foreground=Brushes.SlateGray,TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,10)};
    private Button _quotePreview=null!,_contractPreview=null!;
    private static SolidColorBrush Brush(string color)=>new((Color)ColorConverter.ConvertFromString(color));
    private static TextBlock Hint(string text)=>new(){Text=text,FontSize=12,Foreground=Brush("#64748B"),TextWrapping=TextWrapping.Wrap};
    private StackPanel Card(Panel parent,string title) {
        var content=new StackPanel();content.Children.Add(new TextBlock {Text=title,FontWeight=FontWeights.SemiBold,FontSize=17,Margin=new(0,0,0,14)});
        parent.Children.Add(new Border {Style=(Style)FindResource("SettingsCard"),Child=content});return content;
    }
    private TextBox Input(string key,int tab,int max,bool multiline,TextBlock error) {
        var input=new TextBox {Name=key,Style=(Style)FindResource(multiline?"SettingsMultilineInput":"SettingsInput"),MaxLength=max,
            AcceptsReturn=multiline,TextWrapping=multiline?TextWrapping.Wrap:TextWrapping.NoWrap,
            MinHeight=multiline?96:40,MaxHeight=multiline?200:40,VerticalScrollBarVisibility=multiline?ScrollBarVisibility.Auto:ScrollBarVisibility.Hidden};
        RegisterName(key,input);_fields.Add(key,new(input,error,tab));
        input.TextChanged+=(_,_)=>DraftChanged();return input;
    }
    private static TextBlock ErrorLabel()=>new(){FontSize=12,Foreground=Brush("#B42318"),TextWrapping=TextWrapping.Wrap,Margin=new(0,5,0,0),Visibility=Visibility.Collapsed};
    private FrameworkElement TextField(string key,string label,string hint,int max,int tab=0,bool multiline=false) {
        var panel=new StackPanel {Margin=new(0,0,0,14)};
        panel.Children.Add(new TextBlock {Text=label,Margin=new(0,0,0,6)});
        var error=ErrorLabel();panel.Children.Add(Input(key,tab,max,multiline,error));
        if(hint.Length>0){var help=Hint(hint);help.Margin=new(0,4,0,0);panel.Children.Add(help);}
        panel.Children.Add(error);return panel;
    }
    private void NumericRow(Panel parent,string key,string label,string hint,string unit,int tab) {
        var row=new Grid {Margin=new(0,0,0,12)};
        row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});row.ColumnDefinitions.Add(new(){Width=new GridLength(52)});
        row.RowDefinitions.Add(new(){Height=GridLength.Auto});row.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var description=new StackPanel {VerticalAlignment=VerticalAlignment.Center};description.Children.Add(new TextBlock {Text=label,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
        var help=Hint(hint);help.Margin=new(0,4,0,0);description.Children.Add(help);row.Children.Add(description);
        var error=ErrorLabel();var input=Input(key,tab,32,false,error);input.Width=112;input.TextAlignment=TextAlignment.Right;input.Margin=new(18,0,10,0);Grid.SetColumn(input,1);row.Children.Add(input);
        var unitText=new TextBlock {Text=unit,VerticalAlignment=VerticalAlignment.Center};Grid.SetColumn(unitText,2);row.Children.Add(unitText);
        Grid.SetRow(error,1);Grid.SetColumnSpan(error,3);row.Children.Add(error);
        parent.Children.Add(new Border {BorderBrush=Brush("#E8EDF5"),BorderThickness=new(0,0,0,1),Child=row,Margin=new(0,0,0,8)});
    }
    private Button ActionButton(string name, string text, string icon, RoutedEventHandler click)
    {
        var button = new Button
        {
            Name = name, Content = text, Tag = icon, MinHeight = 42, Margin = new(8, 0, 0, 0),
            Style = (Style)FindResource("WorkspaceToolbarButton")
        };
        RegisterName(name, button);
        button.Click += click;
        return button;
    }
    private void BuildFields() {
        var toolbar=new Grid {Margin=new(0,0,0,14)};
        toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});toolbar.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var note=Hint("Áp dụng cho chứng từ mới; chứng từ cũ giữ nguyên.");note.VerticalAlignment=VerticalAlignment.Center;note.Margin=new(0,0,12,0);toolbar.Children.Add(note);
        var actions=new WrapPanel();
        _quotePreview=ActionButton("PreviewQuotationButton","Xem báo giá","Eye24",PreviewQuotation_Click);
        _contractPreview=ActionButton("PreviewContractButton","Xem hợp đồng","Eye24",PreviewContract_Click);
        actions.Children.Add(_quotePreview);actions.Children.Add(_contractPreview);Grid.SetColumn(actions,1);toolbar.Children.Add(actions);CompanyFields.Children.Add(toolbar);
        var company=Card(CompanyFields,"Thông tin công ty");
        var layout=new Grid();layout.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});layout.ColumnDefinitions.Add(new(){Width=new GridLength(188)});company.Children.Add(layout);
        var form=new Grid {Margin=new(0,0,20,0)};form.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});form.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        for(var i=0;i<4;i++)form.RowDefinitions.Add(new(){Height=GridLength.Auto});layout.Children.Add(form);
        void Place(string key,string label,int max,int row,int col,int span=1) {
            var field=TextField(key,label,"",max);Grid.SetRow(field,row);Grid.SetColumn(field,col);Grid.SetColumnSpan(field,span);
            if(span==1)field.Margin=new(col==1?8:0,0,col==0?8:0,14);form.Children.Add(field);
        }
        Place("CompanyName","Tên công ty *",250,0,0);Place("CompanyTaxCode","Mã số thuế",14,0,1);
        Place("CompanyAddress","Địa chỉ trụ sở *",1000,1,0,2);
        Place("CompanyPhone","Điện thoại",20,2,0);Place("CompanyEmail","Email liên hệ",255,2,1);
        Place("IssuerRepresentative","Người đại diện",250,3,0);Place("IssuerTitle","Chức vụ",150,3,1);
        var logo=new StackPanel {Margin=new(16,0,0,0)};logo.Children.Add(new TextBlock {Text="Logo công ty"});logo.Children.Add(Hint("PNG/JPG · tối đa 512 KB"));
        logo.Children.Add(new Border {Child=_preview,BorderBrush=Brush("#D9E3F0"),BorderThickness=new(1),CornerRadius=new(4),Padding=new(12),Margin=new(0,10,0,0)});
        logo.Children.Add(_logoInfo);
        var upload=ActionButton("ChooseLogoButton","Chọn logo","Image24",Logo_Click);upload.Margin=new(0,0,0,8);logo.Children.Add(upload);
        var clear=ActionButton("DefaultLogoButton","Dùng mặc định","ArrowUndo24",(_,_)=>{_logo=null;_logoType=null;_logoValid=true;ShowLogo();DraftChanged();});clear.Margin=new(0);logo.Children.Add(clear);
        Grid.SetColumn(logo,1);layout.Children.Add(new Border {BorderBrush=Brush("#E8EDF5"),BorderThickness=new(1,0,0,0),Child=logo});Grid.SetColumn((UIElement)layout.Children[^1],1);
        var quote=Card(CompanyFields,"Mặc định báo giá");NumericRow(quote,"DefaultQuotationValidityDays","Hiệu lực","Từ 1 đến 90 ngày","ngày",0);
        quote.Children.Add(TextField("DefaultQuotationNote","Ghi chú","Hiển thị trên báo giá mới. Có thể để trống, tối đa 1.000 ký tự.",1000,multiline:true));
        var legal=Card(CompanyFields,"Điều khoản mẫu cho hợp đồng mới");legal.Children.Add(TextField("DefaultLegalTerms","Nội dung mẫu","Điền sẵn khi tạo hợp đồng mới, người lập có thể chỉnh lại. Để trống hoặc nhập từ 20 đến 20.000 ký tự.",20000,multiline:true));
        var gps=Card(GpsFields,"GPS tài xế");
        NumericRow(gps,"GpsUpdateIntervalSeconds","Chu kỳ cập nhật GPS","Từ 10 đến 60 giây","giây",1);
        NumericRow(gps,"GpsStaleSeconds","Ngưỡng cảnh báo GPS cũ","30–600 giây, ít nhất gấp 3 lần chu kỳ cập nhật","giây",1);
        NumericRow(gps,"GpsRetentionHours","Lưu lịch sử sau chuyến","24–720 giờ; giảm thời gian có thể làm dữ liệu cũ đủ điều kiện dọn dẹp","giờ",1);
        NumericRow(gps,"GpsProximityMeters","Bán kính báo sắp đến","50–500 mét. Chỉ gợi ý, không tự xác nhận đã đến","mét",1);
        NumericRow(Card(GpsFields,"Màn hình quản trị"),"AdminAutoRefreshSeconds","Tự làm mới Tổng quan & Thông báo","Từ 15 đến 120 giây","giây",1);
        NumericRow(Card(SecurityFields,"Thương mại"),"DefaultDepositPercentage","Tỷ lệ đặt cọc mặc định","1–99%, tối đa 2 số lẻ. Chỉ áp dụng hợp đồng mới","%",2);
        var auth=Card(SecurityFields,"Đăng nhập & bảo mật");
        NumericRow(auth,"MaxFailedLoginAttempts","Số lần đăng nhập sai tối đa","Từ 3 đến 10 lần","lần",2);
        NumericRow(auth,"LockoutMinutes","Thời gian khóa tạm","Từ 5 đến 120 phút","phút",2);
        var expiry=Card(SecurityFields,"Thời hạn tài khoản");
        NumericRow(expiry,"TemporaryPasswordHours","Hiệu lực mật khẩu tạm","1–168 giờ; áp dụng khi cấp mật khẩu mới","giờ",2);
        NumericRow(expiry,"CustomerEmailVerificationHours","Liên kết xác thực email","1–168 giờ; áp dụng khi tạo liên kết mới","giờ",2);
    }
    private void ShowInfo(Logistics.Contracts.Settings.SystemInfoResponse data) {
        InfoFields.Children.Clear();InfoFields.Children.Add(new TextBlock {Text="Chỉ hiển thị trạng thái cấu hình, không hiển thị khóa bí mật hoặc kiểm tra kết nối trực tiếp.",Style=(Style)FindResource("Hint"),Margin=new(0,0,0,16)});
        var columns=new Grid();columns.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});columns.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});InfoFields.Children.Add(columns);
        var left=new StackPanel {Margin=new(0,0,8,0)};var right=new StackPanel {Margin=new(8,0,0,0)};Grid.SetColumn(right,1);columns.Children.Add(left);columns.Children.Add(right);
        void Rows(Panel parent,string title,IEnumerable<Logistics.Contracts.Settings.SystemInfoItem> items,bool badges) {
            var card=Card(parent,title);
            foreach(var item in items) {
                var row=new Grid {Margin=new(0,0,0,12)};row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
                row.Children.Add(new TextBlock {Text=item.Name,TextWrapping=TextWrapping.Wrap,Margin=new(0,0,12,0)});
                var value = new TextBlock { Text = item.Value, TextWrapping = TextWrapping.Wrap };
                if (badges)
                    value.Style = (Style)FindResource("SettingsIntegrationPill");
                Grid.SetColumn(value,1);row.Children.Add(value);card.Children.Add(new Border {Child=row,BorderBrush=Brush("#E8EDF5"),BorderThickness=new(0,0,0,1),Margin=new(0,0,0,10)});
            }
        }
        Rows(left,"Kho & quy tắc cố định",data.Information,false);Rows(right,"Trạng thái cấu hình dịch vụ",data.Integrations,true);
    }
}
