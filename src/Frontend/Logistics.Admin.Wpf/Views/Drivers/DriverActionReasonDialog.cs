using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Views.Drivers;

internal sealed class DriverActionReasonDialog : Window
{
 public DriverActionReasonDialog(string title,int maxLength=500)
 {
  maxLength=Math.Clamp(maxLength,1,500);
  Title=title;Width=520;SizeToContent=SizeToContent.Height;ResizeMode=ResizeMode.NoResize;
  WindowStartupLocation=WindowStartupLocation.CenterOwner;FontFamily=new FontFamily("Segoe UI");FontSize=14;
  Background=new SolidColorBrush(Color.FromRgb(245,247,251));
  Resources.MergedDictionaries.Add(new(){Source=new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteStyles.xaml",UriKind.Relative)});
  Resources.MergedDictionaries.Add(new(){Source=new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteListStyles.xaml",UriKind.Relative)});
  NameScope.SetNameScope(this,new NameScope());
  void Name(string name,FrameworkElement element){element.Name=name;RegisterName(name,element);}
  var root=new StackPanel();
  var heading=new TextBlock{Text=title,FontSize=21,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new(24,22,24,16)};root.Children.Add(heading);
  var fields=new StackPanel();fields.Children.Add(new TextBlock{Text="Lý do *",Margin=new(0,0,0,6)});
  var input=new TextBox{Height=100,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,VerticalContentAlignment=VerticalAlignment.Top,Padding=new(10,8,10,8),MaxLength=maxLength};Name("ReasonInput",input);fields.Children.Add(input);
  var error=new TextBlock{Foreground=new SolidColorBrush(Color.FromRgb(180,35,24)),TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed,Margin=new(0,5,0,0)};Name("ReasonError",error);fields.Children.Add(error);
  var count=new TextBlock{Text=$"0/{maxLength}",HorizontalAlignment=HorizontalAlignment.Right,Style=(Style)FindResource("Hint"),Margin=new(0,4,0,0)};fields.Children.Add(count);
  root.Children.Add(new Border{Style=(Style)FindResource("Card"),Margin=new(24,0,24,18),Child=fields});
  var confirm=new Button{Content="Xác nhận",Tag="Checkmark24",Height=40,Style=(Style)FindResource("WorkspacePrimaryButton"),IsDefault=true,IsEnabled=false};Name("ConfirmReasonButton",confirm);
  var cancel=new Button{Content="Hủy",Tag="Dismiss24",Height=40,Style=(Style)FindResource("WorkspaceToolbarButton"),IsCancel=true,Margin=new(0,0,8,0)};Name("CancelReasonButton",cancel);
  void ShowError(string? message){error.Text=message??"";error.Visibility=message is null?Visibility.Collapsed:Visibility.Visible;}
  input.TextChanged+=(_,_)=>{var message=DriverProfileValidation.ReasonError(input.Text,maxLength);ShowError(message);confirm.IsEnabled=message is null;count.Text=$"{input.Text.Length}/{maxLength}";};
  confirm.Click+=(_,_)=>
  {
   if(DriverProfileValidation.ReasonError(input.Text,maxLength) is {} message){ShowError(message);return;}
   Reason=input.Text.Trim();DialogResult=true;
  };
  var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};buttons.Children.Add(cancel);buttons.Children.Add(confirm);
  root.Children.Add(new Border{Background=Brushes.White,BorderBrush=new SolidColorBrush(Color.FromRgb(220,229,241)),BorderThickness=new(0,1,0,0),Padding=new(24,14,24,14),Child=buttons});
  Content=root;Loaded+=(_,_)=>input.Focus();
 }
 public string? Reason{get;private set;}
}